
#include "pch.h"
#include <sddl.h>
#pragma comment (lib, "advapi32.lib")

#include <io.h>
#include <map>
#include <mutex>
#include <string>
#include <sstream>
#include <iostream>
#include <iomanip>
#include <cmath>
#pragma comment (lib, "d3d11.lib")
#pragma comment (lib, "d3dcompiler.lib")
#pragma comment (lib, "dxgi.lib")
#pragma comment (lib, "uuid.lib")
#pragma comment (lib, "dxguid.lib")


#pragma intrinsic(_ReturnAddress)

#define DITHER_GAMMA 2.2
// [LutSwitch] dossier propre (ne pas mélanger avec une installation colordwm/DwmLutGUI).
#define LUTSWITCH_DWM_ROOT "%ProgramData%\\LutSwitch\\dwm"
#define LUT_FOLDER LUTSWITCH_DWM_ROOT "\\luts"
// [valentin-fix] Par défaut, le moteur ne bloque pas l'Independent Flip / DirectFlip / MPO :
// les jeux plein écran gardent leur chemin d'affichage natif (pas de LUT en jeu, pas de
// composition forcée, pas de latence ajoutée).
// [LutSwitch] Valeur initiale lue dans ce fichier à l'injection ; ensuite modifiable à chaud
// par le pipe nommé (commande « COMPOSITION 0|1 »), voir PipeServerThread.
#define FORCE_COMPOSITION_MARKER LUTSWITCH_DWM_ROOT "\\force_composition.on"
#define LUTSWITCH_PIPE_NAME L"\\\\.\\pipe\\LutSwitchDwm"
#define LUTSWITCH_DWM_VERSION "2.2.0"
static volatile bool g_forceComposition = false;
static HMODULE g_hModule = NULL;
static int g_clipboxDiagEnabled = -1; // -1 = pas encore lu

#define RELEASE_IF_NOT_NULL(x) { if (x != NULL) { x->Release(); } }
#define _STRINGIFY(x) #x
#define STRINGIFY(x) _STRINGIFY(x)
#define LOG_FILE_PATH R"(C:\DWMLOG\dwm.log)"
#define MAX_LOG_FILE_SIZE 20 * 1024 * 1024
// Logging stays enabled in release builds on purpose: bug reports need the log
// (see README "Found a bug?"). LOG_ONLY_ONCE keeps it to one line per site.
#if defined(_DEBUG) || 1
#define DEBUG_MODE true
#else
#define DEBUG_MODE false
#endif

#if DEBUG_MODE == true
#define __LOG_ONLY_ONCE(x, y) if (static bool first_log_##y = true) { log_to_file(x); first_log_##y = false; }
#define _LOG_ONLY_ONCE(x, y) __LOG_ONLY_ONCE(x, y)
#define LOG_ONLY_ONCE(x) _LOG_ONLY_ONCE(x, __COUNTER__)
#define MESSAGE_BOX_DBG(x, y) MessageBoxA(NULL, x, "DEBUG HOOK DWM", y);

#define EXECUTE_WITH_LOG(winapi_func_hr) \
	do { \
		HRESULT hr = (winapi_func_hr); \
		if (FAILED(hr)) \
		{ \
			std::stringstream ss; \
			ss << "ERROR AT LINE: " << __LINE__ << " HR: " << hr << " - DETAILS: "; \
			LPSTR error_message = nullptr; \
			FormatMessageA(FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS, \
				NULL, hr, MAKELANGID(LANG_NEUTRAL, SUBLANG_DEFAULT), (LPSTR)&error_message, 0, NULL); \
			ss << error_message; \
			log_to_file(ss.str().c_str()); \
			LocalFree(error_message); \
			throw std::exception(ss.str().c_str()); \
		} \
	} while (false);

#define EXECUTE_D3DCOMPILE_WITH_LOG(winapi_func_hr, error_interface) \
	do { \
		HRESULT hr = (winapi_func_hr); \
		if (FAILED(hr)) \
		{ \
			std::stringstream ss; \
			ss << "ERROR AT LINE: " << __LINE__ << " HR: " << hr << " - DETAILS: "; \
			LPSTR error_message = nullptr; \
			FormatMessageA(FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS, \
				NULL, hr, MAKELANGID(LANG_NEUTRAL, SUBLANG_DEFAULT), (LPSTR)&error_message, 0, NULL); \
			ss << error_message << " - DX COMPILE ERROR: " << (char*)error_interface->GetBufferPointer(); \
			error_interface->Release(); \
			log_to_file(ss.str().c_str()); \
			LocalFree(error_message); \
			throw std::exception(ss.str().c_str()); \
		} \
	} while (false);

#define LOG_ADDRESS(prefix_message, address) \
	{ \
		std::stringstream ss; \
		ss << prefix_message << " 0x" << std::setw(sizeof(address) * 2) << std::setfill('0') << std::hex << (UINT_PTR)address; \
		log_to_file(ss.str().c_str()); \
	}

#else
#define LOG_ONLY_ONCE(x)
#define MESSAGE_BOX_DBG(x, y)
#define EXECUTE_WITH_LOG(winapi_func_hr) winapi_func_hr;
#define EXECUTE_D3DCOMPILE_WITH_LOG(winapi_func_hr, error_interface) winapi_func_hr;
#define LOG_ADDRESS(prefix_message, address)
#endif


#if DEBUG_MODE == true
void log_to_file(const char* log_buf)
{
	CreateDirectoryA("C:\\DWMLOG", NULL);
	FILE* pFile = fopen(LOG_FILE_PATH, "a");
	if (pFile == NULL)
	{
		return;
	}
	fseek(pFile, 0, SEEK_END);
	long size = ftell(pFile);
	if (size > MAX_LOG_FILE_SIZE)
	{
		if (_chsize(_fileno(pFile), 0) == -1)
		{
			fclose(pFile);
			return;
		}
	}
	fseek(pFile, 0, SEEK_END);
	fprintf(pFile, "%s\n", log_buf);
	fclose(pFile);
}

// Diagnostics are opt-in: they only do anything when the marker file exists, so
// a normal install never pays for them. Used to catch a compositor crash or to
// pull the exact dwmcore image that is loaded (it can differ from the file on
// disk after servicing).
static bool MarkerFileExists(const char* path)
{
	DWORD attributes = GetFileAttributesA(path);
	return attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY) == 0;
}

static void LogModuleForAddress(const char* label, void* address)
{
	char line[600];
	HMODULE module = NULL;
	if (address != NULL && GetModuleHandleExA(
		GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
		(LPCSTR)address, &module) && module != NULL)
	{
		char modulePath[MAX_PATH] = {};
		GetModuleFileNameA(module, modulePath, MAX_PATH);
		sprintf_s(line, "%s %s+0x%llX", label, modulePath,
			(unsigned long long)((unsigned char*)address - (unsigned char*)module));
	}
	else
	{
		sprintf_s(line, "%s 0x%llX", label, (unsigned long long)(UINT_PTR)address);
	}
	log_to_file(line);
}

static LONG WINAPI CrashLogFilter(EXCEPTION_POINTERS* exceptionInfo)
{
	if (!MarkerFileExists("C:\\DWMLOG\\crashlog.on") || exceptionInfo == NULL ||
		exceptionInfo->ExceptionRecord == NULL || exceptionInfo->ContextRecord == NULL)
	{
		return EXCEPTION_CONTINUE_SEARCH;
	}

	EXCEPTION_RECORD* record = exceptionInfo->ExceptionRecord;
	CONTEXT* context = exceptionInfo->ContextRecord;
	char line[1024];

	sprintf_s(line, "CRASH code=0x%08X rip=0x%llX", record->ExceptionCode,
		(unsigned long long)(UINT_PTR)record->ExceptionAddress);
	log_to_file(line);

	if (record->NumberParameters >= 2)
	{
		sprintf_s(line, "CRASH access=%s address=0x%llX",
			record->ExceptionInformation[0] == 0 ? "read" :
			record->ExceptionInformation[0] == 1 ? "write" : "execute",
			(unsigned long long)record->ExceptionInformation[1]);
		log_to_file(line);
	}

	sprintf_s(line,
		"CRASH rsp=0x%llX rbp=0x%llX rax=0x%llX rbx=0x%llX rcx=0x%llX rdx=0x%llX rsi=0x%llX rdi=0x%llX "
		"r8=0x%llX r9=0x%llX r10=0x%llX r11=0x%llX r12=0x%llX r13=0x%llX r14=0x%llX r15=0x%llX",
		(unsigned long long)context->Rsp, (unsigned long long)context->Rbp,
		(unsigned long long)context->Rax, (unsigned long long)context->Rbx,
		(unsigned long long)context->Rcx, (unsigned long long)context->Rdx,
		(unsigned long long)context->Rsi, (unsigned long long)context->Rdi,
		(unsigned long long)context->R8, (unsigned long long)context->R9,
		(unsigned long long)context->R10, (unsigned long long)context->R11,
		(unsigned long long)context->R12, (unsigned long long)context->R13,
		(unsigned long long)context->R14, (unsigned long long)context->R15);
	log_to_file(line);

	LogModuleForAddress("CRASH at", record->ExceptionAddress);

	UINT_PTR stackBase = (UINT_PTR)context->Rsp;
	int logged = 0;
	for (int offset = 0; offset < 0x800 && logged < 40; offset += 8)
	{
		unsigned long long value = 0;
		__try
		{
			value = *(unsigned long long*)(stackBase + offset);
		}
		__except (EXCEPTION_EXECUTE_HANDLER)
		{
			break;
		}

		HMODULE module = NULL;
		if (value < 0x10000) continue;
		if (!GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
			GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCSTR)(UINT_PTR)value, &module) || module == NULL)
		{
			continue;
		}

		char label[64];
		sprintf_s(label, "CRASH stack[0x%X]", offset);
		LogModuleForAddress(label, (void*)(UINT_PTR)value);
		logged++;
	}

	return EXCEPTION_CONTINUE_SEARCH;
}

static void DumpModuleIfRequested(HMODULE module, const MODULEINFO* moduleInfo)
{
	if (!MarkerFileExists("C:\\DWMLOG\\dumpdwmcore.on")) return;

	FILE* file = fopen("C:\\DWMLOG\\dwmcore.loaded.dll", "wb");
	if (file == NULL) return;

	size_t written = fwrite(module, 1, moduleInfo->SizeOfImage, file);
	fclose(file);

	char line[200];
	sprintf_s(line, "Dumped loaded dwmcore: %llu bytes from 0x%llX",
		(unsigned long long)written, (unsigned long long)(UINT_PTR)module);
	log_to_file(line);
}
#endif

static int g_DynamicSwapChainOffset = -1;
struct RtvCacheEntry {
	ID3D11Texture2D* texture;
	ID3D11RenderTargetView* rtv;
};

struct DeviceContext {
	ID3D11Device* device = NULL;
	ID3D11DeviceContext* deviceContext = NULL;
	ID3D11VertexShader* vertexShader = NULL;
	ID3D11PixelShader* pixelShader = NULL;
	ID3D11InputLayout* inputLayout = NULL;
	ID3D11Buffer* vertexBuffer = NULL;
	UINT numVerts = 4;
	UINT stride = 4 * sizeof(float);
	UINT offset = 0;
	D3D11_TEXTURE2D_DESC backBufferDesc = {};
	D3D11_TEXTURE2D_DESC textureDesc[2] = {};
	ID3D11SamplerState* samplerState = NULL;
	ID3D11Texture2D* texture[2] = {NULL, NULL};
	ID3D11ShaderResourceView* textureView[2] = {NULL, NULL};
	ID3D11SamplerState* noiseSamplerState = NULL;
	ID3D11ShaderResourceView* noiseTextureView = NULL;
	ID3D11Buffer* constantBuffer = NULL;

	RtvCacheEntry rtvCache[16] = {};
	int rtvCacheCount = 0;

	int lastLutSize[2] = {-1, -1};
	bool lastIsHdr[2] = {false, false};

	ID3D11ShaderResourceView* lutTextureViews[64] = {};
};

std::map<ID3D11Device*, DeviceContext*> g_deviceContexts;
std::mutex g_deviceMutex;
#if DEBUG_MODE == true
void print_error(const char* prefix_message)
{
	DWORD errorCode = GetLastError();
	LPSTR errorMessage = nullptr;
	FormatMessageA(FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS,
	               nullptr, errorCode, MAKELANGID(LANG_NEUTRAL, SUBLANG_DEFAULT), (LPSTR)&errorMessage, 0, nullptr);

	char message_buf[100];
	sprintf(message_buf, "%s: %s - error code: %u", prefix_message, errorMessage, errorCode);
	log_to_file(message_buf);
	return;
}
#endif


unsigned int lut_index(const unsigned int b, const unsigned int g, const unsigned int r, const unsigned int c,
                       const unsigned int lut_size)
{
	return lut_size * lut_size * 4 * b + lut_size * 4 * g + 4 * r + c;
}

#define LUT_ACCESS_INDEX(lut, b, g, r, c, lut_size) (*((float*)(lut) + lut_index(b, g, r, c, lut_size)))


void* get_relative_address(void* instruction_address, int offset, int instruction_size)
{
	int relative_offset = *(int*)((unsigned char*)instruction_address + offset);

	return (unsigned char*)instruction_address + instruction_size + relative_offset;
}


const unsigned char COverlayContext_Present_bytes[] = {
	0x48, 0x89, 0x5c, 0x24, 0x08, 0x48, 0x89, 0x74, 0x24, 0x10, 0x57, 0x48, 0x83, 0xec, 0x40, 0x48, 0x8b, 0xb1, 0x20,
	0x2c, 0x00, 0x00, 0x45, 0x8b, 0xd0, 0x48, 0x8b, 0xfa, 0x48, 0x8b, 0xd9, 0x48, 0x85, 0xf6, 0x0f, 0x85
};
const int IOverlaySwapChain_IDXGISwapChain_offset = -0x118;

const unsigned char COverlayContext_IsCandidateDirectFlipCompatible_bytes[] = {
	0x48, 0x89, 0x7c, 0x24, 0x20, 0x55, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57, 0x48, 0x8b, 0xec, 0x48, 0x83,
	0xec, 0x40
};
const unsigned char COverlayContext_OverlaysEnabled_bytes[] = {
	0x75, 0x04, 0x32, 0xc0, 0xc3, 0xcc, 0x83, 0x79, 0x30, 0x01, 0x0f, 0x97, 0xc0, 0xc3
};

const int COverlayContext_DeviceClipBox_offset = -0x120;

const int IOverlaySwapChain_HardwareProtected_offset = -0xbc;


const unsigned char COverlayContext_Present_bytes_w11[] = {
	0x40, 0x53, 0x55, 0x56, 0x57, 0x41, 0x56, 0x41, 0x57, 0x48, 0x81, 0xEC, 0x88, 0x00, 0x00, 0x00, 0x48, 0x8B, 0x05,
	'?', '?', '?', '?', 0x48, 0x33, 0xC4, 0x48, 0x89, 0x44, 0x24, 0x78, 0x48
};
const int IOverlaySwapChain_IDXGISwapChain_offset_w11 = 0xE0;


const unsigned char COverlayContext_IsCandidateDirectFlipCompatible_bytes_w11[] = {
	0x40, 0x55, 0x53, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57, 0x48, 0x8B, 0xEC, 0x48, 0x83, 0xEC,
	0x68, 0x48,
};


const unsigned char COverlayContext_OverlaysEnabled_bytes_w11[] = {
	0x83, 0x3D, '?', '?', '?', '?', '?', 0x75, 0x04
};

int COverlayContext_DeviceClipBox_offset_w11 = 0x466C;

const int IOverlaySwapChain_HardwareProtected_offset_w11 = -0x144;



const unsigned char COverlayContext_Present_bytes_w11_24h2[] = {
	0x4C, 0x8B, 0xDC, 0x56, 0x41, 0x56
};

const int IOverlaySwapChain_IDXGISwapChain_offset_w11_24h2 = 0x108;

const unsigned char COverlayContext_IsCandidateDirectFlipCompatible_bytes_w11_24h2[] = {
	0x48, 0x8B, 0xC4, 0x48, 0x89, 0x58, '?', 0x48, 0x89, 0x68, '?', 0x48, 0x89, 0x70, '?', 0x48, 0x89, 0x78, '?', 0x41, 0x56, 0x48, 0x83, 0xEC, 0x20, 0x33, 0xDB
};

const unsigned char COverlayContext_OverlaysEnabled_bytes_relative_w11_24h2[] = {
	0xE8, '?', '?', '?', '?', 0x84, 0xC0, 0xB8, 0x04, 0x00, 0x00, 0x00
};

int COverlayContext_DeviceClipBox_offset_w11_24h2 = 0x53E8;

const int IOverlaySwapChain_HardwareProtected_offset_w11_24h2 = 0x64;



const unsigned char COverlayContext_Present_bytes_w11_25h2[] = {
	0x40, 0x55, 0x53, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57, 0x48, 0x8D, 0x6C,
	0x24, 0xF9, 0x48, 0x81, 0xEC, 0xF8, 0x00, 0x00, 0x00, 0x48, 0x8B, 0x05,
	'?', '?', '?', '?', 0x48, 0x33, 0xC4, 0x48, 0x89, 0x45, 0xEF, 0x4C, 0x8B, 0x65, '?', 0x48, 0x8B, 0xD9
};

// Builds 26100.9xxx / 26200+ / 26300 (25H2 & 26H2 enablement packages) shifted
// the COverlayContext::Present stack frame from 0xF8 to 0x98 and load r13
// instead of r12. Same prologue shape otherwise.
const unsigned char COverlayContext_Present_bytes_w11_25h2b[] = {
	0x40, 0x55, 0x53, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57, 0x48, 0x8D, 0x6C,
	0x24, 0xF9, 0x48, 0x81, 0xEC, 0x98, 0x00, 0x00, 0x00, 0x48, 0x8B, 0x05,
	'?', '?', '?', '?', 0x48, 0x33, 0xC4, 0x48, 0x89, 0x45, 0xEF, 0x4C, 0x8B, 0x6D, '?', 0x48, 0x8B, 0xF9
};


const unsigned char COverlayContext_IsCandidateDirectFlipCompatible_bytes_w11_25h2[] = {
	0x48, 0x8B, 0xC4, 0x48, 0x89, 0x58, 0x08, 0x48, 0x89, 0x68, 0x10, 0x48, 0x89, 0x70, 0x18, 0x48,
	0x89, 0x78, 0x20, 0x41, 0x56, 0x48, 0x83, 0xEC, 0x20, 0x33, 0xDB
};


const unsigned char COverlayContext_OverlaysEnabled_bytes_w11_25h2[] = {
	0x83, 0x3D, '?', '?', '?', '?', 0x05, 0x74, 0x09, 0x83, 0x79, 0x28, 0x01, 0x0F, 0x97, 0xC0, 0xC3
};


const unsigned char CWindowContext_IsCandidateDirectFlipCompatible_bytes_w11_25h2[] = {
	0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x74, 0x24, 0x10, 0x57, 0x48, 0x83, 0xEC, 0x20, 0x41, 0x8B, 0xD9, 0x48, 0x8B, 0xF2, 0x4C, 0x8B, 0x01, 0x48, 0x8B, 0xF9
};


const unsigned char CCompSwapChain_IsCandidateDirectFlipCompatible_bytes_w11_25h2[] = {
	0x48, 0x8B, 0xC4, 0x48, 0x89, 0x58, 0x08, 0x48, 0x89, 0x68, 0x10, 0x48, 0x89, 0x70, 0x18, 0x48, 0x89, 0x78, 0x20, 0x41, 0x56, 0x48, 0x83, 0xEC, 0x20, 0x33, 0xDB, 0x41, 0x8B, 0xF0
};


const unsigned char CCompVisual_IsCandidateForPromotion_bytes_w11_25h2[] = {
	0x48, 0x89, 0x5C, 0x24, 0x10, 0x48, 0x89, 0x74, 0x24, 0x18, 0x57, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x8B, 0x01, 0x41, 0x8B, 0xD1, 0x48, 0x8B, 0xF1
};


int COverlayContext_DeviceClipBox_offset_w11_25h2 = 0x7698;

const int IOverlaySwapChain_HardwareProtected_offset_w11_25h2 = 0x4C;


const int IOverlaySwapChain_GetSwapChain_vtable_offset_w11_25h2 = 0x108;


bool isWindows11 = false;
bool isWindows11_23h2 = false;
bool isWindows11_24h2 = false;
bool isWindows11_25h2 = false;


static int* g_pOverlayTestMode = NULL;

// [LutSwitch] OverlayTestMode : on mémorise la valeur d'origine avant de la forcer à 5 et on la
// rend telle quelle (l'ancien code la remettait à 0, ce qui écrasait le réglage registre =5).
#define OVERLAY_NOT_SAVED (-0x7fffffff)
static int g_overlayTestModeSaved = OVERLAY_NOT_SAVED;
static void ApplyOverlayTestMode(bool force)
{
	if (g_pOverlayTestMode == NULL) return;
	if (force)
	{
		if (g_overlayTestModeSaved == OVERLAY_NOT_SAVED) g_overlayTestModeSaved = *g_pOverlayTestMode;
		*g_pOverlayTestMode = 5;
	}
	else if (g_overlayTestModeSaved != OVERLAY_NOT_SAVED)
	{
		*g_pOverlayTestMode = g_overlayTestModeSaved;
		g_overlayTestModeSaved = OVERLAY_NOT_SAVED;
	}
}

bool aob_match_inverse(const void* buf1, const void* mask, const int buf_len)
{
	for (int i = 0; i < buf_len; ++i)
	{
		if (((unsigned char*)buf1)[i] != ((unsigned char*)mask)[i] && ((unsigned char*)mask)[i] != '?')
		{
			return true;
		}
	}
	return false;
}

char shaders[] = R"(
    struct VS_INPUT {
	float2 pos : POSITION;
	float2 tex : TEXCOORD;
};

struct VS_OUTPUT {
	float4 pos : SV_POSITION;
	float2 tex : TEXCOORD;
};

Texture2D backBufferTex : register(t0);
Texture3D lutTex : register(t1);
SamplerState smp : register(s0);

Texture2D noiseTex : register(t2);
SamplerState noiseSmp : register(s1);

cbuffer ConstantBuffer : register(b0) {
    int lutSize;
    bool hdr;
};

static float3x3 scrgb_to_bt2100 = {
2939026994.L / 585553224375.L, 9255011753.L / 3513319346250.L,   173911579.L / 501902763750.L,
  76515593.L / 138420033750.L, 6109575001.L / 830520202500.L,    75493061.L / 830520202500.L,
  12225392.L / 93230009375.L, 1772384008.L / 2517210253125.L, 18035212433.L / 2517210253125.L,
};

static float3x3 bt2100_to_scrgb = {
 348196442125.L / 1677558947.L, -123225331250.L / 1677558947.L,  -15276242500.L / 1677558947.L,
-579752563250.L / 37238079773.L, 5273377093000.L / 37238079773.L,  -38864558125.L / 37238079773.L,
 -12183628000.L / 5369968309.L, -472592308000.L / 37589778163.L, 5256599974375.L / 37589778163.L,
};

static float m1 = 1305 / 8192.;
static float m2 = 2523 / 32.;
static float c1 = 107 / 128.;
static float c2 = 2413 / 128.;
static float c3 = 2392 / 128.;

float3 SampleLut(float3 index) {
	float3 tex = (index + 0.5) / lutSize;
	return lutTex.Sample(smp, tex).rgb;
}


void barycentricWeight(float3 r, out float4 bary, out int3 vert2, out int3 vert3) {
	vert2 = int3(0, 0, 0); vert3 = int3(1, 1, 1);
	int3 c = r.xyz >= r.yzx;
	bool c_xy = c.x; bool c_yz = c.y; bool c_zx = c.z;
	bool c_yx = !c.x; bool c_zy = !c.y; bool c_xz = !c.z;
	bool cond;  float3 s = float3(0, 0, 0);
#define ORDER(X, Y, Z)                   \
            cond = c_ ## X ## Y && c_ ## Y ## Z; \
            s = cond ? r.X ## Y ## Z : s;        \
            vert2.X = cond ? 1 : vert2.X;        \
            vert3.Z = cond ? 0 : vert3.Z;
	ORDER(x, y, z)   ORDER(x, z, y)   ORDER(z, x, y)
		ORDER(z, y, x)   ORDER(y, z, x)   ORDER(y, x, z)
		bary = float4(1 - s.x, s.z, s.x - s.y, s.y - s.z);
}

float3 LutTransformTetrahedral(float3 rgb) {
	float3 lutIndex = rgb * (lutSize - 1);
	float4 bary; int3 vert2; int3 vert3;
	barycentricWeight(frac(lutIndex), bary, vert2, vert3);

	float3 base = floor(lutIndex);
	return bary.x * SampleLut(base) +
		bary.y * SampleLut(base + 1) +
		bary.z * SampleLut(base + vert2) +
		bary.w * SampleLut(base + vert3);
}

float3 pq_eotf(float3 e) {
	return pow(max((pow(e, 1 / m2) - c1), 0) / (c2 - c3 * pow(e, 1 / m2)), 1 / m1);
}

float3 pq_inv_eotf(float3 y) {
	return pow((c1 + c2 * pow(y, m1)) / (1 + c3 * pow(y, m1)), m2);
}

float3 OrderedDither(float3 rgb, float2 pos) {
	float3 low = floor(rgb * 255) / 255;
	float3 high = low + 1.0 / 255;

	float3 rgb_linear = pow(rgb,)" STRINGIFY(DITHER_GAMMA) R"();
	float3 low_linear = pow(low,)" STRINGIFY(DITHER_GAMMA) R"();
	float3 high_linear = pow(high,)" STRINGIFY(DITHER_GAMMA) R"();

	float noise = noiseTex.Sample(noiseSmp, pos / )" STRINGIFY(NOISE_SIZE) R"().x;
	float3 threshold = lerp(low_linear, high_linear, noise);

	return lerp(low, high, rgb_linear > threshold);
}

VS_OUTPUT VS(VS_INPUT input) {
	VS_OUTPUT output;
	output.pos = float4(input.pos, 0, 1);
	output.tex = input.tex;
	return output;
}

float4 PS(VS_OUTPUT input) : SV_TARGET{
	float3 sample = backBufferTex.Sample(smp, input.tex).rgb;

	if (hdr) {
		float3 hdr10_sample = pq_inv_eotf(saturate(mul(scrgb_to_bt2100, sample)));

		float3 hdr10_res = LutTransformTetrahedral(hdr10_sample);

		float3 scrgb_res = mul(bt2100_to_scrgb, pq_eotf(hdr10_res));

		return float4(scrgb_res, 1);
	}
	else {
		float3 res = LutTransformTetrahedral(sample);

		res = OrderedDither(res, input.pos.xy);

		return float4(res, 1);
	}
}
)";



struct lutData
{
	int left;
	int top;
	int size;
	bool isHdr;
	// [LutSwitch] composition par écran, d'après le nom du fichier : « _force » = jeux toujours composés
	// sur cet écran ; « _desk » = bureau seulement, jamais de composition forcée ; sinon = réglage global.
	int compMode;

	float* rawLut;
};
#define LUT_COMP_GLOBAL 0
#define LUT_COMP_FORCE 1
#define LUT_COMP_DESK 2
static volatile bool g_anyLutForced = false;

void DrawRectangle(struct tagRECT* rect, int index, DeviceContext* ctx)
{
	float width = ctx->backBufferDesc.Width;
	float height = ctx->backBufferDesc.Height;

	float screenLeft = rect->left / width;
	float screenTop = rect->top / height;
	float screenRight = rect->right / width;
	float screenBottom = rect->bottom / height;

	float left = screenLeft * 2 - 1;
	float top = screenTop * -2 + 1;
	float right = screenRight * 2 - 1;
	float bottom = screenBottom * -2 + 1;

	width = ctx->textureDesc[index].Width;
	height = ctx->textureDesc[index].Height;
	float texLeft = rect->left / width;
	float texTop = rect->top / height;
	float texRight = rect->right / width;
	float texBottom = rect->bottom / height;

	float vertexData[] = {
		left, bottom, texLeft, texBottom,
		left, top, texLeft, texTop,
		right, bottom, texRight, texBottom,
		right, top, texRight, texTop
	};

	D3D11_MAPPED_SUBRESOURCE resource;
	EXECUTE_WITH_LOG(ctx->deviceContext->Map(ctx->vertexBuffer, 0, D3D11_MAP_WRITE_DISCARD, 0, &resource))
	memcpy(resource.pData, vertexData, ctx->stride * ctx->numVerts);
	ctx->deviceContext->Unmap(ctx->vertexBuffer, 0);

	ctx->deviceContext->IASetVertexBuffers(0, 1, &ctx->vertexBuffer, &ctx->stride, &ctx->offset);

	ctx->deviceContext->Draw(ctx->numVerts, 0);
}

int numLuts;

lutData* luts;

bool ParseLUT(lutData* lut, char* filename)
{
	FILE* file = fopen(filename, "r");
	if (file == NULL) return false;

	char line[256];
	int lutSize = 0;

	while (fgets(line, sizeof(line), file))
	{
		if (sscanf(line, "LUT_3D_SIZE %d", &lutSize) == 1)
		{
			break;
		}
	}

	// The previous version trusted whatever the file said and used unsigned math,
	// so a huge or negative size wrapped around and LUT_ACCESS_INDEX wrote past the
	// buffer. DWM runs this parser on files the user drops in, so validate first.
	// 128 is far beyond any real LUT (DisplayCAL/Resolve ship 17 to 65) and keeps a
	// hostile file from asking DWM for gigabytes.
	if (lutSize < 2 || lutSize > 128)
	{
		fclose(file);
		return false;
	}

	const size_t entries = (size_t)lutSize * (size_t)lutSize * (size_t)lutSize;
	float* rawLut = (float*)calloc(entries * 4, sizeof(float));
	if (rawLut == NULL)
	{
		fclose(file);
		return false;
	}

	for (int b = 0; b < lutSize; b++)
	{
		for (int g = 0; g < lutSize; g++)
		{
			for (int r = 0; r < lutSize; r++)
			{
				while (1)
				{
					if (!fgets(line, sizeof(line), file))
					{
						fclose(file);
						free(rawLut);
						return false;
					}
					
					// LutSwitch : ArgyllCMS (collink) écrit ses .cube avec une espace en début de ligne ;
					// l'ancienne version ignorait ces lignes et rejetait la LUT. On saute les blancs initiaux.
					char* p = line;
					while (*p == ' ' || *p == '\t') p++;

					if (p[0] == '#' || p[0] == '\n' || p[0] == '\r' || p[0] == '\0')
						continue;

					if ((p[0] >= '0' && p[0] <= '9') || p[0] == '-' || p[0] == '.')
					{
						float red, green, blue;

						if (sscanf(p, "%f %f %f", &red, &green, &blue) != 3)
						{
							fclose(file);
							free(rawLut);
							return false;
						}
						LUT_ACCESS_INDEX(rawLut, b, g, r, 0, lutSize) = red;
						LUT_ACCESS_INDEX(rawLut, b, g, r, 1, lutSize) = green;
						LUT_ACCESS_INDEX(rawLut, b, g, r, 2, lutSize) = blue;
						LUT_ACCESS_INDEX(rawLut, b, g, r, 3, lutSize) = 1;

						break;
					}
				}
			}
		}
	}
	fclose(file);
	lut->size = lutSize;
	lut->rawLut = rawLut;
	return true;
}

static void FreeLutArray(lutData* arr, int n)
{
	if (arr == NULL) return;
	for (int i = 0; i < n; i++) { if (arr[i].rawLut) free(arr[i].rawLut); }
	free(arr);
}

// [LutSwitch] lit toutes les LUT du dossier dans un tableau neuf (pas les globales) : sert à l'injection et au
// rechargement à chaud (commande RELOAD). En cas d'échec, rien n'est gardé.
static bool LoadLutFolder(const char* folder, lutData** outLuts, int* outNum, bool* outForced)
{
	*outLuts = NULL; *outNum = 0; *outForced = false;
	lutData* luts = NULL;
	int numLuts = 0;
	bool anyForced = false;
	WIN32_FIND_DATAA findData;

	char path[MAX_PATH];
	if (sprintf_s(path, "%s\\*", folder) <= 0) return false;
	HANDLE hFind = FindFirstFileA(path, &findData);
	if (hFind == INVALID_HANDLE_VALUE) return false;
	do
	{
		if (!(findData.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY))
		{
			char filePath[MAX_PATH];
			char* fileName = findData.cFileName;

			// A deep %TEMP% luts path used to overflow MAX_PATH here via strcat.
			if (sprintf_s(filePath, "%s\\%s", folder, fileName) <= 0)
			{
				continue;
			}

			int left = 0, top = 0;
			if (sscanf(fileName, "%d_%d", &left, &top) != 2)
			{
				continue;
			}

			if (numLuts >= 64) { LOG_ONLY_ONCE("Plus de 64 LUT : les suivantes sont ignorees") continue; }
			lutData* grown = (lutData*)realloc(luts, (size_t)(numLuts + 1) * sizeof(lutData));
			if (grown == NULL)
			{
				LOG_ONLY_ONCE("Out of memory growing LUT table")
				FindClose(hFind);
				FreeLutArray(luts, numLuts);
				return false;
			}
			luts = grown;

			lutData* lut = &luts[numLuts];
			lut->left = left;
			lut->top = top;
			lut->isHdr = strstr(fileName, "hdr") != NULL;
			lut->compMode = strstr(fileName, "_force") != NULL ? LUT_COMP_FORCE : strstr(fileName, "_desk") != NULL ? LUT_COMP_DESK : LUT_COMP_GLOBAL;
			if (lut->compMode == LUT_COMP_FORCE) anyForced = true;
			lut->size = 0;
			lut->rawLut = NULL;

			if (!ParseLUT(lut, filePath))
			{
				LOG_ONLY_ONCE("LUT could not be parsed")
				FindClose(hFind);
				if (lut->rawLut) { free(lut->rawLut); lut->rawLut = NULL; }
				FreeLutArray(luts, numLuts);
				return false;
			}
			numLuts++;
		}
	}
	while (FindNextFileA(hFind, &findData) != 0);
	FindClose(hFind);
	*outLuts = luts; *outNum = numLuts; *outForced = anyForced;
	return true;
}

bool AddLUTs(char* folder)
{
	lutData* l = NULL; int n = 0; bool f = false;
	if (!LoadLutFolder(folder, &l, &n, &f)) return false;
	FreeLutArray(luts, numLuts);
	luts = l; numLuts = n; g_anyLutForced = f;
	return true;
}

// Contexts are short-lived on 25H2 (monitor layout changes, fullscreen
// transitions, DWM recovery), and a pointer can be recycled for a different
// context. Entries therefore carry a last-seen stamp and expire: a stale entry
// must not keep returning "LUT active" for a context that no longer presents.
struct LutTarget
{
	void* context;
	ULONGLONG lastSeen;
};

int numLutTargets;
LutTarget* lutTargets;



static void* g_primaryHdrContext = NULL;
static ULONGLONG g_primaryHdrLastSeen = 0;
static std::mutex g_primaryHdrMutex;

// The HDR context that owns the primary overlay can disappear when a monitor
// layout changes. It is only used as an identity key (never dereferenced), but
// a recycled address must not inherit the old context's fallback behaviour:
// a context that stops presenting is dropped after five seconds.
static void* GetPrimaryHdrContext()
{
	std::lock_guard<std::mutex> lock(g_primaryHdrMutex);
	if (g_primaryHdrContext != NULL && GetTickCount64() - g_primaryHdrLastSeen > 5000)
	{
		g_primaryHdrContext = NULL;
	}
	return g_primaryHdrContext;
}

static void NoteHdrContext(void* context)
{
	std::lock_guard<std::mutex> lock(g_primaryHdrMutex);
	if (g_primaryHdrContext == NULL || g_primaryHdrContext == context)
	{
		g_primaryHdrContext = context;
		g_primaryHdrLastSeen = GetTickCount64();
	}
}

static void ResetPrimaryHdrContext()
{
	std::lock_guard<std::mutex> lock(g_primaryHdrMutex);
	g_primaryHdrContext = NULL;
	g_primaryHdrLastSeen = 0;
}

static std::mutex g_lutTargetsMutex;

static const ULONGLONG LUT_TARGET_TTL_MS = 5000;

bool IsLUTActive(void* target)
{
	std::lock_guard<std::mutex> lock(g_lutTargetsMutex);
	ULONGLONG now = GetTickCount64();
	for (int i = 0; i < numLutTargets;)
	{
		if (now - lutTargets[i].lastSeen > LUT_TARGET_TTL_MS)
		{
			lutTargets[i] = lutTargets[--numLutTargets];
			continue;
		}
		if (lutTargets[i].context == target)
		{
			lutTargets[i].lastSeen = now;
			return true;
		}
		i++;
	}
	return false;
}

void SetLUTActive(void* target)
{
	std::lock_guard<std::mutex> lock(g_lutTargetsMutex);
	ULONGLONG now = GetTickCount64();
	for (int i = 0; i < numLutTargets; i++)
	{
		if (lutTargets[i].context == target)
		{
			lutTargets[i].lastSeen = now;
			return;
		}
	}

	// The old code called realloc() straight into the global: on failure the
	// original block leaked and the next line wrote through NULL.
	LutTarget* grown = (LutTarget*)realloc(lutTargets, (size_t)(numLutTargets + 1) * sizeof(LutTarget));
	if (grown == NULL) return;
	lutTargets = grown;
	lutTargets[numLutTargets].context = target;
	lutTargets[numLutTargets].lastSeen = now;
	numLutTargets++;
}

void UnsetLUTActive(void* target)
{
	std::lock_guard<std::mutex> lock(g_lutTargetsMutex);
	for (int i = 0; i < numLutTargets; i++)
	{
		if (lutTargets[i].context == target)
		{
			lutTargets[i] = lutTargets[--numLutTargets];
			if (numLutTargets == 0)
			{
				free(lutTargets);
				lutTargets = NULL;
			}
			else
			{
				LutTarget* shrunk = (LutTarget*)realloc(lutTargets, (size_t)numLutTargets * sizeof(LutTarget));
				if (shrunk != NULL) lutTargets = shrunk;
			}
			return;
		}
	}
}

// ---------------------------------------------------------------------------
// 25H2 device clip box
//
// The clip box (the monitor rectangle used to pick which LUT applies) sits in
// the context's real object, but the offset moved between builds (26200,
// 26100.9xxx and 26300 all differ) and older code simply hardcoded 0x4D0.
// A wrong offset reads unrelated memory, which is how a multi-monitor setup
// ends up applying the primary monitor's LUT everywhere.
//
// Instead of trusting a build-specific literal, find the rect whose width and
// height match the swapchain that is about to be filtered. That check cannot
// pass for a random field, and it re-runs if DWM's layout changes.
// ---------------------------------------------------------------------------
static int g_clipBoxOffset = 0x4D0;
static int g_clipBoxKind = 0;   // 0 = int rect, 1 = float rect
static int g_clipBoxBase = 0;   // 0 = *(void**)context, 1 = context
static bool g_clipBoxVerified = false;
static bool g_clipBoxLogged = false;
static std::mutex g_clipBoxMutex;

static void* ReadContextPointer(void* context)
{
	__try
	{
		return *(void**)context;
	}
	__except (EXCEPTION_EXECUTE_HANDLER)
	{
		return NULL;
	}
}

static bool TryReadClipBoxInt(unsigned char* base, int offset, int width, int height, int* left, int* top)
{
	__try
	{
		int* rect = (int*)(base + offset);
		int l = rect[0];
		int t = rect[1];
		int r = rect[2];
		int b = rect[3];
		if (r - l == width && b - t == height &&
			l >= -32768 && l <= 32768 && t >= -32768 && t <= 32768)
		{
			*left = l;
			*top = t;
			return true;
		}
	}
	__except (EXCEPTION_EXECUTE_HANDLER)
	{
	}
	return false;
}

static bool TryReadClipBoxFloat(unsigned char* base, int offset, int width, int height, int* left, int* top)
{
	__try
	{
		float* rect = (float*)(base + offset);
		float l = rect[0];
		float t = rect[1];
		float r = rect[2];
		float b = rect[3];
		if (fabs((double)(r - l) - (double)width) <= 1.0 &&
			fabs((double)(b - t) - (double)height) <= 1.0 &&
			l >= -32768.0f && l <= 32768.0f && t >= -32768.0f && t <= 32768.0f)
		{
			*left = (int)l;
			*top = (int)t;
			return true;
		}
	}
	__except (EXCEPTION_EXECUTE_HANDLER)
	{
	}
	return false;
}

static void LogClipBoxFound()
{
	if (g_clipBoxLogged) return;
	char message[160];
	sprintf_s(message, "25H2 clip box: base=%s offset=0x%X kind=%s",
		g_clipBoxBase == 0 ? "realObj" : "context", g_clipBoxOffset,
		g_clipBoxKind == 0 ? "int" : "float");
	log_to_file(message);
	g_clipBoxLogged = true;
}

static void LogClipBoxDiagnostics(void* realObject)
{
	if (g_clipboxDiagEnabled < 0) g_clipboxDiagEnabled = MarkerFileExists("C:\\DWMLOG\\clipbox.on") ? 1 : 0;
	if (!g_clipboxDiagEnabled) return;
	static bool logged = false;
	if (logged) return;
	logged = true;

	void* vtable = NULL;
	void* slot32 = NULL;
	__try
	{
		vtable = *(void**)realObject;
		slot32 = *(void**)((unsigned char*)vtable + 0x100);
	}
	__except (EXCEPTION_EXECUTE_HANDLER)
	{
	}

	char line[400];
	sprintf_s(line, "clipbox diag: obj=0x%llX vtable=0x%llX slot32=0x%llX",
		(unsigned long long)(UINT_PTR)realObject, (unsigned long long)(UINT_PTR)vtable,
		(unsigned long long)(UINT_PTR)slot32);
	log_to_file(line);

	static const int offsets[] = { 0x4D0, 0x7678, 0x7680, 0x7698 };
	for (int i = 0; i < ARRAYSIZE(offsets); i++)
	{
		int asInt[4] = {};
		float asFloat[4] = {};
		__try
		{
			int* intRect = (int*)((unsigned char*)realObject + offsets[i]);
			float* floatRect = (float*)((unsigned char*)realObject + offsets[i]);
			for (int j = 0; j < 4; j++)
			{
				asInt[j] = intRect[j];
				asFloat[j] = floatRect[j];
			}
		}
		__except (EXCEPTION_EXECUTE_HANDLER)
		{
		}
		sprintf_s(line, "clipbox diag: +0x%X int=(%d,%d,%d,%d) float=(%.1f,%.1f,%.1f,%.1f)",
			offsets[i], asInt[0], asInt[1], asInt[2], asInt[3],
			asFloat[0], asFloat[1], asFloat[2], asFloat[3]);
		log_to_file(line);
	}
}

static bool ResolveClipBox25h2(void* context, int width, int height, int* left, int* top)
{
	if (context == NULL || width <= 0 || height <= 0) return false;

	// The clip box lives in the context's real object. When DWM is tearing a
	// context down that pointer is already NULL; guessing at offsets past a
	// NULL base is how the compositor used to die in GetDeviceClipBox.
	void* realObject = ReadContextPointer(context);
	if (realObject == NULL)
	{
		LOG_ONLY_ONCE("25H2 clip box: context has no real object, skipping")
		return false;
	}

	LogClipBoxDiagnostics(realObject);

	std::lock_guard<std::mutex> lock(g_clipBoxMutex);

	void* bases[2] = { realObject, context };

	if (g_clipBoxVerified)
	{
		unsigned char* base = (unsigned char*)bases[g_clipBoxBase];
		if (base != NULL)
		{
			bool ok = g_clipBoxKind == 0
				? TryReadClipBoxInt(base, g_clipBoxOffset, width, height, left, top)
				: TryReadClipBoxFloat(base, g_clipBoxOffset, width, height, left, top);
			if (ok) return true;
		}
		g_clipBoxVerified = false;
	}

	// Candidate layouts, verified against the swapchain that is about to be
	// filtered: a wrong offset does not produce a RECT whose size matches the
	// back buffer. No blind scan: reading every 4 bytes of an unknown object
	// was what produced the false 0x7698 hit and crashed DWM later.
	static const int intOffsets[] = { 0x4D0 };
	// GetDeviceClipBox returns a clip-box object; the rect inside it starts at
	// +8 or +0x18 depending on the context flags, which yields these offsets.
	static const int floatOffsets[] = { 0x7698, 0x7688, 0x7690, 0x7680 };

	for (int b = 0; b < 2; b++)
	{
		unsigned char* base = (unsigned char*)bases[b];
		if (base == NULL) continue;

		for (int i = 0; i < ARRAYSIZE(floatOffsets); i++)
		{
			if (TryReadClipBoxFloat(base, floatOffsets[i], width, height, left, top))
			{
				g_clipBoxBase = b;
				g_clipBoxOffset = floatOffsets[i];
				g_clipBoxKind = 1;
				g_clipBoxVerified = true;
				LogClipBoxFound();
				return true;
			}
		}
		for (int i = 0; i < ARRAYSIZE(intOffsets); i++)
		{
			if (TryReadClipBoxInt(base, intOffsets[i], width, height, left, top))
			{
				g_clipBoxBase = b;
				g_clipBoxOffset = intOffsets[i];
				g_clipBoxKind = 0;
				g_clipBoxVerified = true;
				LogClipBoxFound();
				return true;
			}
		}
	}

	return false;
}

static bool ReadLegacyCoords(void* context, int* left, int* top)
{
	__try
	{
		void* basePtr = context != NULL ? *(void**)context : NULL;
		if (basePtr == NULL) return false;

		if (isWindows11_24h2)
		{
			float* rect = (float*)((unsigned char*)basePtr + COverlayContext_DeviceClipBox_offset_w11_24h2);
			*left = (int)rect[0];
			*top = (int)rect[1];

			if (*left == 0 && *top == 0 && (rect[2] != 0 || rect[3] != 0))
			{
				*left = (int)rect[2];
				*top = (int)rect[3];
			}
			return true;
		}

		if (isWindows11_23h2 || isWindows11)
		{
			float* rect = (float*)((unsigned char*)basePtr + COverlayContext_DeviceClipBox_offset_w11);
			*left = (int)rect[0];
			*top = (int)rect[1];

			if (*left == 0 && *top == 0 && (rect[2] != 0 || rect[3] != 0))
			{
				*left = (int)rect[2];
				*top = (int)rect[3];
			}
			return true;
		}

		float* rect = (float*)((unsigned char*)basePtr + COverlayContext_DeviceClipBox_offset);
		*left = (int)rect[0];
		*top = (int)rect[1];
		return true;
	}
	__except (EXCEPTION_EXECUTE_HANDLER)
	{
		return false;
	}
}

struct LutLookupCache
{
	void* context;
	lutData* lut;
	bool hdr;
	int index;
	int width;
	int height;
	ULONGLONG stamp; // [valentin-fix] les résultats négatifs expirent après 2 s
};

// [valentin-fix] cache à plusieurs entrées, résultats négatifs compris : un écran SANS LUT
// (ton LG) ne refait plus toute la résolution du clip box à chaque image.
#define LUT_LOOKUP_CACHE_SIZE 8
static LutLookupCache g_lutLookupCacheArr[LUT_LOOKUP_CACHE_SIZE] = {};
static bool g_lutLookupCacheUsed[LUT_LOOKUP_CACHE_SIZE] = {};
static int g_lutLookupCacheNext = 0;
static std::mutex g_lutLookupMutex;

// [valentin-fix] État LUT connu d'un contexte d'après le cache, SANS délai d'expiration :
// 1 = ce contexte (écran) a une LUT, 0 = il n'en a pas, -1 = jamais vu ; [LutSwitch] 2 = LUT « _force », 3 = LUT « _desk ».
// Sert à décider des flips en mode force_composition : l'ancien test IsLUTActive() expirait
// après 5 s sans présentation DWM (bureau immobile), et le jeu suivant partait alors en
// Independent Flip => la LUT « sautait » et ne revenait plus.
static int ContextLutState(void* context)
{
	std::lock_guard<std::mutex> lock(g_lutLookupMutex);
	int state = -1;
	for (int c = 0; c < LUT_LOOKUP_CACHE_SIZE; c++)
	{
		if (g_lutLookupCacheUsed[c] && g_lutLookupCacheArr[c].context == context)
		{
			if (g_lutLookupCacheArr[c].lut != NULL)
			{
				int m = g_lutLookupCacheArr[c].lut->compMode;
				return m == LUT_COMP_FORCE ? 2 : m == LUT_COMP_DESK ? 3 : 1;
			}
			state = 0;
		}
	}
	return state;
}

static bool ShouldBlockFlip(void* context);

static volatile LONG g_shuttingDown = 0;
static volatile LONG g_initialized = 0;
static volatile LONG g_shutdownDone = 0;

// [LutSwitch] Diagnostic : écran dont la position n'a pas pu être lue (une fois par contexte). Journalise les rectangles
// trouvés aux emplacements candidats (et autour) pour retrouver la bonne disposition sur cette version de dwmcore.
static void* g_unresolvedLogged[16] = {};
static void LogUnresolvedContext(void* context, int width, int height)
{
	for (int i = 0; i < 16; i++) { if (g_unresolvedLogged[i] == context) return; }
	for (int i = 0; i < 16; i++) { if (g_unresolvedLogged[i] == NULL) { g_unresolvedLogged[i] = context; break; } }
	char m[256];
	void* realObject = ReadContextPointer(context);
	sprintf_s(m, "Position illisible : ctx=%p realObj=%p %dx%d", context, realObject, width, height);
	log_to_file(m);
	void* bases[2] = { realObject, context };
	for (int b = 0; b < 2; b++)
	{
		unsigned char* base = (unsigned char*)bases[b];
		if (base == NULL) continue;
		// balayage borné et protégé : rectangles float plausibles dont la taille vaut celle de l'écran (ou l'inverse)
		for (int off = 0; off <= 0x9000; off += 4)
		{
			__try
			{
				float* r = (float*)(base + off);
				float w = r[2] - r[0], h = r[3] - r[1];
				if (w > 100 && h > 100 && r[0] > -20000 && r[0] < 20000 && r[1] > -20000 && r[1] < 20000 &&
					((fabs(w - width) <= 1 && fabs(h - height) <= 1) || (fabs(w - height) <= 1 && fabs(h - width) <= 1)))
				{
					sprintf_s(m, "  %s+0x%X float rect %.0f,%.0f,%.0f,%.0f", b == 0 ? "realObj" : "context", off, r[0], r[1], r[2], r[3]);
					log_to_file(m);
				}
				int* q = (int*)(base + off);
				int wi = q[2] - q[0], hi = q[3] - q[1];
				if (wi == width && hi == height && q[0] > -20000 && q[0] < 20000 && q[1] > -20000 && q[1] < 20000)
				{
					sprintf_s(m, "  %s+0x%X int rect %d,%d,%d,%d", b == 0 ? "realObj" : "context", off, q[0], q[1], q[2], q[3]);
					log_to_file(m);
				}
			}
			__except (EXCEPTION_EXECUTE_HANDLER) { break; }
		}
	}
}
lutData* GetLUTDataFromCOverlayContext(void* context, bool hdr, int* out_index, int width, int height)
{
	if (context == NULL || g_shuttingDown) return NULL;

	{
		std::lock_guard<std::mutex> lock(g_lutLookupMutex);
		for (int c = 0; c < LUT_LOOKUP_CACHE_SIZE; c++)
		{
			const LutLookupCache& e = g_lutLookupCacheArr[c];
			if (g_lutLookupCacheUsed[c] && e.context == context && e.hdr == hdr &&
				e.width == width && e.height == height &&
				(e.lut != NULL || GetTickCount64() - e.stamp < 2000))
			{
				if (out_index) *out_index = e.index;
				return e.lut;
			}
		}
	}

	
	if ((g_forceComposition || g_anyLutForced) && g_pOverlayTestMode != NULL)
	{
		ApplyOverlayTestMode(true);
	}

	
	int left = 0, top = 0;
	bool gotCoords = false;
	if (isWindows11_25h2)
	{
		gotCoords = ResolveClipBox25h2(context, width, height, &left, &top);
	}
	else
	{
		gotCoords = ReadLegacyCoords(context, &left, &top);
	}

	// [LutSwitch] une ligne par résolution (le résultat est mis en cache par contexte) : permet de vérifier quel écran reçoit quelle LUT.
	char message_buf[160];
	sprintf(message_buf, "GetLUT: ctx=%p %dx%d left=%d, top=%d, hdr=%d, gotCoords=%d", context, width, height, left, top, (int)hdr, (int)gotCoords);
	if (gotCoords) log_to_file(message_buf); // contextes illisibles : réessayés à chaque image, pas journalisés

	auto remember = [&](lutData* lut, int index) -> lutData*
	{
		{
			std::lock_guard<std::mutex> lock(g_lutLookupMutex);
			// Un contexte qu'on n'a pas su résoudre (gotCoords faux, en cours de destruction)
			// n'est pas mis en cache négatif : il sera réessayé à l'image suivante.
			if (lut != NULL || gotCoords)
			{
				int slot = g_lutLookupCacheNext;
				g_lutLookupCacheNext = (g_lutLookupCacheNext + 1) % LUT_LOOKUP_CACHE_SIZE;
				LutLookupCache& e = g_lutLookupCacheArr[slot];
				e.context = context;
				e.lut = lut;
				e.hdr = hdr;
				e.index = index;
				e.width = width;
				e.height = height;
				e.stamp = GetTickCount64();
				g_lutLookupCacheUsed[slot] = true;
			}
		}
		if (out_index) *out_index = index;
		return lut;
	};

	// On 25H2 a context that cannot be resolved is not "the only monitor"; it
	// is a context DWM is already tearing down. Falling through to the
	// single-LUT path there applies a LUT to a dying swapchain.
	if (isWindows11_25h2 && !gotCoords)
	{
		if (ReadContextPointer(context) != NULL) LogUnresolvedContext(context, width, height);
		return remember(NULL, -1);
	}

	for (int i = 0; i < numLuts; i++)
	{
		if (luts[i].left == left && luts[i].top == top && luts[i].isHdr == hdr)
		{
			return remember(&luts[i], i);
		}
	}

	if ((isWindows11_25h2 || isWindows11_24h2 || isWindows11) && GetPrimaryHdrContext() == context)
	{
		for (int i = 0; i < numLuts; i++)
		{
			if (luts[i].left == left && luts[i].top == top && luts[i].isHdr != hdr)
			{
				return remember(&luts[i], i);
			}
		}
	}

	// [LutSwitch] repli « une seule LUT = le seul écran » d'origine : seulement si la position de l'écran est
	// illisible. Position lue et différente = un AUTRE écran : sans ce garde-fou, la LUT du C49 s'appliquait aussi
	// au LG (constaté le 10/12/2026 avec la correction par écran).
	if (numLuts == 1 && luts[0].isHdr == hdr && !gotCoords)
	{
		return remember(&luts[0], 0);
	}

	return remember(NULL, -1);
}

// [LutSwitch] textures 3D des LUT d'un appareil D3D (à l'initialisation et au rechargement à chaud).
static void CreateLutViews(DeviceContext* ctx)
{
	for (int i = 0; i < numLuts && i < 64; i++)
	{
		lutData* lut = &luts[i];
		if (!lut->rawLut) continue;

		D3D11_TEXTURE3D_DESC desc = {};
		desc.Width = lut->size;
		desc.Height = lut->size;
		desc.Depth = lut->size;
		desc.MipLevels = 1;
		desc.Format = DXGI_FORMAT_R32G32B32A32_FLOAT;
		desc.Usage = D3D11_USAGE_IMMUTABLE;
		desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;

		D3D11_SUBRESOURCE_DATA initData;
		initData.pSysMem = lut->rawLut;
		initData.SysMemPitch = lut->size * 4 * sizeof(float);
		initData.SysMemSlicePitch = lut->size * lut->size * 4 * sizeof(float);

		ID3D11Texture3D* tex;
		EXECUTE_WITH_LOG(ctx->device->CreateTexture3D(&desc, &initData, &tex))
		EXECUTE_WITH_LOG(ctx->device->CreateShaderResourceView((ID3D11Resource*)tex, NULL, &ctx->lutTextureViews[i]))
		tex->Release();
	}
}
void InitializeDeviceContext(ID3D11Device* inputDevice, DeviceContext* ctx)
{
	try
	{
		ctx->device = inputDevice;
		ctx->device->AddRef();
		LOG_ONLY_ONCE("Device successfully gathered")
		LOG_ADDRESS("The device address is: ", ctx->device)

		ctx->device->GetImmediateContext(&ctx->deviceContext);
		LOG_ONLY_ONCE("Got context after device")
		LOG_ADDRESS("The Device context is located at address: ", ctx->deviceContext)
		{
			// [valentin-fix] compilation HLSL une seule fois, réutilisée pour chaque nouveau device DWM
			static ID3DBlob* s_vsBlob = NULL;
			if (s_vsBlob == NULL)
			{
				ID3DBlob* compile_error_interface;
				EXECUTE_D3DCOMPILE_WITH_LOG(
					D3DCompile(shaders, sizeof shaders, NULL, NULL, NULL, "VS", "vs_5_0", 0, 0, &s_vsBlob, &
						compile_error_interface), compile_error_interface)
			}
			ID3DBlob* vsBlob = s_vsBlob;
			vsBlob->AddRef();


			LOG_ONLY_ONCE("Vertex shader compiled successfully")
			EXECUTE_WITH_LOG(ctx->device->CreateVertexShader(vsBlob->GetBufferPointer(),
				vsBlob->GetBufferSize(), NULL, &ctx->vertexShader))


			LOG_ONLY_ONCE("Vertex shader created successfully")
			D3D11_INPUT_ELEMENT_DESC inputElementDesc[] =
			{
				{"POSITION", 0, DXGI_FORMAT_R32G32_FLOAT, 0, 0, D3D11_INPUT_PER_VERTEX_DATA, 0},
				{
					"TEXCOORD", 0, DXGI_FORMAT_R32G32_FLOAT, 0, D3D11_APPEND_ALIGNED_ELEMENT,
					D3D11_INPUT_PER_VERTEX_DATA, 0
				}
			};
			EXECUTE_WITH_LOG(ctx->device->CreateInputLayout(inputElementDesc, ARRAYSIZE(inputElementDesc),
				vsBlob->GetBufferPointer(),
				vsBlob->GetBufferSize(), &ctx->inputLayout))

			vsBlob->Release();
		}
		{
			static ID3DBlob* s_psBlob = NULL;
			if (s_psBlob == NULL)
			{
				ID3DBlob* compile_error_interface;
				EXECUTE_D3DCOMPILE_WITH_LOG(
					D3DCompile(shaders, sizeof shaders, NULL, NULL, NULL, "PS", "ps_5_0", 0, 0, &s_psBlob, &
						compile_error_interface), compile_error_interface)
			}
			ID3DBlob* psBlob = s_psBlob;
			psBlob->AddRef();

			LOG_ONLY_ONCE("Pixel shader compiled successfully")
			ctx->device->CreatePixelShader(psBlob->GetBufferPointer(),
			                          psBlob->GetBufferSize(), NULL, &ctx->pixelShader);
			psBlob->Release();
		}
		{
			ctx->stride = 4 * sizeof(float);
			ctx->numVerts = 4;
			ctx->offset = 0;

			D3D11_BUFFER_DESC vertexBufferDesc = {};
			vertexBufferDesc.ByteWidth = ctx->stride * ctx->numVerts;
			vertexBufferDesc.Usage = D3D11_USAGE_DYNAMIC;
			vertexBufferDesc.BindFlags = D3D11_BIND_VERTEX_BUFFER;
			vertexBufferDesc.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;

			EXECUTE_WITH_LOG(ctx->device->CreateBuffer(&vertexBufferDesc, NULL, &ctx->vertexBuffer))
		}
		{
			D3D11_SAMPLER_DESC samplerDesc = {};
			samplerDesc.Filter = D3D11_FILTER_MIN_MAG_MIP_POINT;
			samplerDesc.AddressU = samplerDesc.AddressV = samplerDesc.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
			samplerDesc.ComparisonFunc = D3D11_COMPARISON_NEVER;

			EXECUTE_WITH_LOG(ctx->device->CreateSamplerState(&samplerDesc, &ctx->samplerState))
		}
		CreateLutViews(ctx);
		{
			D3D11_SAMPLER_DESC samplerDesc = {};
			samplerDesc.Filter = D3D11_FILTER_MIN_MAG_MIP_POINT;
			samplerDesc.AddressU = samplerDesc.AddressV = samplerDesc.AddressW = D3D11_TEXTURE_ADDRESS_WRAP;
			samplerDesc.ComparisonFunc = D3D11_COMPARISON_NEVER;

			EXECUTE_WITH_LOG(ctx->device->CreateSamplerState(&samplerDesc, &ctx->noiseSamplerState))
		}
		{
			D3D11_TEXTURE2D_DESC desc = {};
			desc.Width = NOISE_SIZE;
			desc.Height = NOISE_SIZE;
			desc.MipLevels = 1;
			desc.ArraySize = 1;
			desc.Format = DXGI_FORMAT_R32_FLOAT;
			desc.SampleDesc.Count = 1;
			desc.SampleDesc.Quality = 0;
			desc.Usage = D3D11_USAGE_IMMUTABLE;
			desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;

			float noise[NOISE_SIZE][NOISE_SIZE];

			for (int i = 0; i < NOISE_SIZE; i++)
			{
				for (int j = 0; j < NOISE_SIZE; j++)
				{
					noise[i][j] = (noiseBytes[i][j] + 0.5) / 256;
				}
			}

			D3D11_SUBRESOURCE_DATA initData;
			initData.pSysMem = noise;
			initData.SysMemPitch = sizeof(noise[0]);

			ID3D11Texture2D* tex;
			EXECUTE_WITH_LOG(ctx->device->CreateTexture2D(&desc, &initData, &tex))
			EXECUTE_WITH_LOG(ctx->device->CreateShaderResourceView((ID3D11Resource*)tex, NULL, &ctx->noiseTextureView))
			tex->Release();
		}
		{
			D3D11_BUFFER_DESC constantBufferDesc = {};
			constantBufferDesc.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
			constantBufferDesc.ByteWidth = 16;
			constantBufferDesc.Usage = D3D11_USAGE_DYNAMIC;
			constantBufferDesc.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;

			EXECUTE_WITH_LOG(ctx->device->CreateBuffer(&constantBufferDesc, NULL, &ctx->constantBuffer))
			LOG_ONLY_ONCE("Final buffer created in InitializeStuff")
		}
	}
	catch (std::exception& ex)
	{
		std::stringstream ex_message;
		ex_message << "Exception caught at line " << __LINE__ << ": " << ex.what() << std::endl;
		LOG_ONLY_ONCE(ex_message.str().c_str())
		throw;
	}
	catch (...)
	{
		std::stringstream ex_message;
		ex_message << "Exception caught at line " << __LINE__ << ": " << std::endl;
		LOG_ONLY_ONCE(ex_message.str().c_str())
		throw;
	}
}

DeviceContext* GetOrCreateDeviceContext(ID3D11Device* dev)
{
    std::lock_guard<std::mutex> lock(g_deviceMutex);
    auto it = g_deviceContexts.find(dev);
    if (it != g_deviceContexts.end()) return it->second;
    DeviceContext* ctx = new DeviceContext();
    InitializeDeviceContext(dev, ctx);
    g_deviceContexts[dev] = ctx;
    return ctx;
}

void UninitializeStuff()
{
	std::lock_guard<std::mutex> lock(g_deviceMutex);
	for (auto& pair : g_deviceContexts)
	{
		DeviceContext* ctx = pair.second;
		RELEASE_IF_NOT_NULL(ctx->device)
		RELEASE_IF_NOT_NULL(ctx->deviceContext)
		RELEASE_IF_NOT_NULL(ctx->vertexShader)
		RELEASE_IF_NOT_NULL(ctx->pixelShader)
		RELEASE_IF_NOT_NULL(ctx->inputLayout)
		RELEASE_IF_NOT_NULL(ctx->vertexBuffer)
		RELEASE_IF_NOT_NULL(ctx->samplerState)
		for (int i = 0; i < 2; i++)
		{
			RELEASE_IF_NOT_NULL(ctx->texture[i])
			RELEASE_IF_NOT_NULL(ctx->textureView[i])
		}
		for (int i = 0; i < ctx->rtvCacheCount; i++)
		{
			RELEASE_IF_NOT_NULL(ctx->rtvCache[i].rtv)
		}
		ctx->rtvCacheCount = 0;
		RELEASE_IF_NOT_NULL(ctx->noiseSamplerState)
		RELEASE_IF_NOT_NULL(ctx->noiseTextureView)
		RELEASE_IF_NOT_NULL(ctx->constantBuffer)
		for (int i = 0; i < numLuts; i++)
		{
			RELEASE_IF_NOT_NULL(ctx->lutTextureViews[i])
		}
		delete ctx;
	}
	g_deviceContexts.clear();

	{
		std::lock_guard<std::mutex> lookupLock(g_lutLookupMutex);
		for (int c = 0; c < LUT_LOOKUP_CACHE_SIZE; c++) { g_lutLookupCacheArr[c] = {}; g_lutLookupCacheUsed[c] = false; }
		g_lutLookupCacheNext = 0;
	}
	{
		std::lock_guard<std::mutex> clipLock(g_clipBoxMutex);
		g_clipBoxVerified = false;
		g_clipBoxLogged = false;
	}
	ResetPrimaryHdrContext();

	for (int i = 0; i < numLuts; i++)
	{
		if (luts[i].rawLut) {
			free(luts[i].rawLut);
			luts[i].rawLut = NULL;
		}
	}
	free(luts);
	luts = NULL;
	{
		std::lock_guard<std::mutex> targetLock(g_lutTargetsMutex);
		free(lutTargets);
		lutTargets = NULL;
		numLutTargets = 0;
	}
	// Counters must be cleared too, otherwise a second UninitializeStuff (or a
	// stale render callback) walks freed memory.
	numLuts = 0;
	g_anyLutForced = false;
}


// ───────────── [LutSwitch] rechargement à chaud des LUT (commande RELOAD) ─────────────
// Le thread IPC lit les fichiers dans un tableau en attente ; le thread de rendu de DWM l'installe au début de la
// présentation suivante (textures D3D recréées sur le thread qui s'en sert), sous verrou exclusif : aucune
// présentation n'utilise l'ancien tableau pendant l'échange. Évite retrait + ré-injection (≈ 4 s) à chaque changement.
struct SrwSharedGuard { SRWLOCK* l; SrwSharedGuard(SRWLOCK* x) : l(x) { AcquireSRWLockShared(l); } ~SrwSharedGuard() { ReleaseSRWLockShared(l); } };
struct SrwExclusiveGuard { SRWLOCK* l; SrwExclusiveGuard(SRWLOCK* x) : l(x) { AcquireSRWLockExclusive(l); } ~SrwExclusiveGuard() { ReleaseSRWLockExclusive(l); } };
static SRWLOCK g_lutsLock = SRWLOCK_INIT;
static std::mutex g_reloadMutex;
static lutData* g_pendingLuts = NULL;
static int g_pendingNum = 0;
static bool g_pendingForced = false;
static volatile LONG g_reloadPending = 0;
static volatile LONG g_reloadGeneration = 0;

static void QueueLutReload(lutData* newLuts, int n, bool forced)
{
	std::lock_guard<std::mutex> g(g_reloadMutex);
	FreeLutArray(g_pendingLuts, g_pendingNum);
	g_pendingLuts = newLuts; g_pendingNum = n; g_pendingForced = forced;
	InterlockedExchange(&g_reloadPending, 1);
}

static void ApplyPendingReload()
{
	if (InterlockedCompareExchange(&g_reloadPending, 0, 0) == 0) return;
	SrwExclusiveGuard ex(&g_lutsLock);
	lutData* nl; int nn; bool nf;
	{
		std::lock_guard<std::mutex> g(g_reloadMutex);
		if (g_reloadPending == 0) return;
		nl = g_pendingLuts; nn = g_pendingNum; nf = g_pendingForced;
		g_pendingLuts = NULL; g_pendingNum = 0;
		InterlockedExchange(&g_reloadPending, 0);
	}
	// 1) plus aucune référence à l'ancien tableau dans le cache (ContextLutState le lit sous ce verrou)
	{
		std::lock_guard<std::mutex> lookupLock(g_lutLookupMutex);
		for (int c = 0; c < LUT_LOOKUP_CACHE_SIZE; c++) { g_lutLookupCacheArr[c] = {}; g_lutLookupCacheUsed[c] = false; }
		g_lutLookupCacheNext = 0;
	}
	// 2) échange du tableau et des textures de chaque appareil
	{
		std::lock_guard<std::mutex> lock(g_deviceMutex);
		for (auto& pair : g_deviceContexts)
		{
			for (int i = 0; i < 64; i++) { RELEASE_IF_NOT_NULL(pair.second->lutTextureViews[i]) pair.second->lutTextureViews[i] = NULL; }
		}
		lutData* old = luts; int oldN = numLuts;
		luts = nl; numLuts = nn; g_anyLutForced = nf;
		FreeLutArray(old, oldN);
		for (auto& pair : g_deviceContexts)
		{
			try { CreateLutViews(pair.second); }
			catch (...) { log_to_file("RELOAD : creation des textures LUT impossible pour un appareil"); }
		}
	}
	{
		std::lock_guard<std::mutex> targetLock(g_lutTargetsMutex);
		free(lutTargets);
		lutTargets = NULL;
		numLutTargets = 0;
	}
	ApplyOverlayTestMode(g_forceComposition || g_anyLutForced);
	InterlockedIncrement(&g_reloadGeneration);
	char m[96];
	sprintf_s(m, "LutSwitch IPC: LUT rechargees a chaud (%d)", nn);
	log_to_file(m);
}

bool RenderLUT(void* cOverlayContext, ID3D11Texture2D* backBuffer, struct tagRECT* rects, int numRects, DeviceContext* ctx)
{
	ID3D11RenderTargetView* renderTargetView;

	D3D11_TEXTURE2D_DESC newBackBufferDesc;
	backBuffer->GetDesc(&newBackBufferDesc);

	int index = -1;
	if (newBackBufferDesc.Format == DXGI_FORMAT_B8G8R8A8_UNORM ||
	    newBackBufferDesc.Format == DXGI_FORMAT_R8G8B8A8_UNORM ||
	    newBackBufferDesc.Format == DXGI_FORMAT_B8G8R8A8_UNORM_SRGB ||
	    newBackBufferDesc.Format == DXGI_FORMAT_R8G8B8A8_UNORM_SRGB ||
	    newBackBufferDesc.Format == DXGI_FORMAT_R10G10B10A2_UNORM)
	{
		index = 0;
	}
	else if (newBackBufferDesc.Format == DXGI_FORMAT_R16G16B16A16_FLOAT)
	{
		index = 1;

		if (isWindows11_25h2)
		{
			NoteHdrContext(cOverlayContext);
		}
	}

	int lut_index = 0;
	lutData* lut;
	if (index == -1)
	{
		char fm[96]; sprintf_s(fm, "RenderLUT : format %d non pris en charge (%ux%u)", (int)newBackBufferDesc.Format, newBackBufferDesc.Width, newBackBufferDesc.Height);
		static int s_fmtLogged = 0; if (s_fmtLogged++ < 8) log_to_file(fm);
	}
	if (index == -1 || !(lut = GetLUTDataFromCOverlayContext(cOverlayContext, index == 1, &lut_index,
		(int)newBackBufferDesc.Width, (int)newBackBufferDesc.Height)))
	{
		char message[256];
		sprintf(message, "LUT not found for index %d", index);
		LOG_ONLY_ONCE(message)
		return false;
	}

	D3D11_TEXTURE2D_DESC oldTextureDesc = ctx->textureDesc[index];
	if (newBackBufferDesc.Width > oldTextureDesc.Width || newBackBufferDesc.Height > oldTextureDesc.Height)
	{
		if (ctx->texture[index] != NULL)
		{
			ctx->texture[index]->Release();
			ctx->textureView[index]->Release();
		}

		UINT newWidth = max(newBackBufferDesc.Width, oldTextureDesc.Width);
		UINT newHeight = max(newBackBufferDesc.Height, oldTextureDesc.Height);

		D3D11_TEXTURE2D_DESC newTextureDesc;

		newTextureDesc = newBackBufferDesc;
		newTextureDesc.Width = newWidth;
		newTextureDesc.Height = newHeight;
		newTextureDesc.Usage = D3D11_USAGE_DEFAULT;
		newTextureDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
		newTextureDesc.CPUAccessFlags = 0;
		newTextureDesc.MiscFlags = 0;

		ctx->textureDesc[index] = newTextureDesc;

		EXECUTE_WITH_LOG(ctx->device->CreateTexture2D(&ctx->textureDesc[index], NULL, &ctx->texture[index]))
		EXECUTE_WITH_LOG(
			ctx->device->CreateShaderResourceView((ID3D11Resource*)ctx->texture[index], NULL, &ctx->textureView[index]))
	}

	ctx->backBufferDesc = newBackBufferDesc;
	renderTargetView = NULL;
	for (int i = 0; i < ctx->rtvCacheCount; i++)
	{
		if (ctx->rtvCache[i].texture == backBuffer)
		{
			renderTargetView = ctx->rtvCache[i].rtv;
			renderTargetView->AddRef();
			break;
		}
	}

	if (renderTargetView == NULL)
	{
		if (ctx->rtvCacheCount >= 16)
		{
			RELEASE_IF_NOT_NULL(ctx->rtvCache[0].rtv)
			for (int i = 0; i < 15; i++) ctx->rtvCache[i] = ctx->rtvCache[i+1];
			ctx->rtvCacheCount--;
		}
		EXECUTE_WITH_LOG(ctx->device->CreateRenderTargetView((ID3D11Resource*)backBuffer, NULL, &ctx->rtvCache[ctx->rtvCacheCount].rtv))
		ctx->rtvCache[ctx->rtvCacheCount].texture = backBuffer;
		renderTargetView = ctx->rtvCache[ctx->rtvCacheCount].rtv;
		renderTargetView->AddRef();
		ctx->rtvCacheCount++;
	}

	const D3D11_VIEWPORT d3d11_viewport(0, 0, (float)ctx->backBufferDesc.Width, (float)ctx->backBufferDesc.Height, 0.0f, 1.0f);
	ctx->deviceContext->RSSetViewports(1, &d3d11_viewport);

	ctx->deviceContext->OMSetRenderTargets(1, &renderTargetView, NULL);
	renderTargetView->Release();

	ctx->deviceContext->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
	ctx->deviceContext->IASetInputLayout(ctx->inputLayout);
	ctx->deviceContext->VSSetShader(ctx->vertexShader, NULL, 0);
	ctx->deviceContext->PSSetShader(ctx->pixelShader, NULL, 0);
	ctx->deviceContext->PSSetSamplers(0, 1, &ctx->samplerState);
	ctx->deviceContext->PSSetSamplers(1, 1, &ctx->noiseSamplerState);

	ctx->deviceContext->PSSetShaderResources(0, 1, &ctx->textureView[index]);
	ctx->deviceContext->PSSetShaderResources(1, 1, &ctx->lutTextureViews[lut_index]);
	ctx->deviceContext->PSSetShaderResources(2, 1, &ctx->noiseTextureView);

	static int lastLutSize[2] = {-1, -1};
	static bool lastIsHdr[2] = {false, false};

	if (lastLutSize[index] != lut->size || lastIsHdr[index] != (index == 1))
	{
		int constantData[4] = {lut->size, index == 1};
		D3D11_MAPPED_SUBRESOURCE resource;
		EXECUTE_WITH_LOG(ctx->deviceContext->Map((ID3D11Resource*)ctx->constantBuffer, 0, D3D11_MAP_WRITE_DISCARD, 0, &resource))
		memcpy(resource.pData, constantData, sizeof(constantData));
		ctx->deviceContext->Unmap((ID3D11Resource*)ctx->constantBuffer, 0);
		
		lastLutSize[index] = lut->size;
		lastIsHdr[index] = (index == 1);
	}

	ctx->deviceContext->PSSetConstantBuffers(0, 1, &ctx->constantBuffer);

	
	
	D3D11_BOX sourceBox;
	sourceBox.left = 0;
	sourceBox.top = 0;
	sourceBox.front = 0;
	sourceBox.right = ctx->backBufferDesc.Width;
	sourceBox.bottom = ctx->backBufferDesc.Height;
	sourceBox.back = 1;
	ctx->deviceContext->CopySubresourceRegion((ID3D11Resource*)ctx->texture[index], 0, 0, 0, 0, (ID3D11Resource*)backBuffer, 0, &sourceBox);

	for (int i = 0; i < numRects; i++)
	{
		DrawRectangle(&rects[i], index, ctx);
	}

	return true;
}

bool ApplyLUT_impl(void* cOverlayContext, IDXGISwapChain* swapChain, struct tagRECT* rects, int numRects)
{
	try
	{
		ID3D11Device* dev;
		EXECUTE_WITH_LOG(swapChain->GetDevice(IID_ID3D11Device, (void**)&dev))
		DeviceContext* ctx = GetOrCreateDeviceContext(dev);

		LOG_ONLY_ONCE("Init done, continuing with LUT application")

		ID3D11Texture2D* backBuffer;
		EXECUTE_WITH_LOG(swapChain->GetBuffer(0, IID_ID3D11Texture2D, (void**)&backBuffer))

		bool result = RenderLUT(cOverlayContext, backBuffer, rects, numRects, ctx);
		backBuffer->Release();
		dev->Release();
		return result;
	}
	catch (std::exception& ex)
	{
		std::stringstream ex_message;
		ex_message << "Exception caught at line " << __LINE__ << ": " << ex.what() << std::endl;
		LOG_ONLY_ONCE(ex_message.str().c_str())
		return false;
	}
	catch (...)
	{
		std::stringstream ex_message;
		ex_message << "Exception caught at line " << __LINE__ << std::endl;
		LOG_ONLY_ONCE(ex_message.str().c_str())
		return false;
	}
}


bool ApplyLUTDirect_impl(void* cOverlayContext, ID3D11Texture2D* backBuffer, struct tagRECT* rects, int numRects)
{
	try
	{
		ID3D11Device* dev;
		backBuffer->GetDevice(&dev);
		DeviceContext* ctx = GetOrCreateDeviceContext(dev);
		bool result = RenderLUT(cOverlayContext, backBuffer, rects, numRects, ctx);
		dev->Release();
		return result;
	}
	catch (std::exception& ex)
	{
		std::stringstream ex_message;
		ex_message << "Exception caught at line " << __LINE__ << ": " << ex.what() << std::endl;
		LOG_ONLY_ONCE(ex_message.str().c_str())
		return false;
	}
	catch (...)
	{
		std::stringstream ex_message;
		ex_message << "Exception caught at line " << __LINE__ << std::endl;
		LOG_ONLY_ONCE(ex_message.str().c_str())
		return false;
	}
}

// Fail-safe wrappers: a bad buffer/pointer inside DWM must never take down the
// compositor. C++ catch() does not intercept access violations, __except does.
bool ApplyLUT(void* cOverlayContext, IDXGISwapChain* swapChain, struct tagRECT* rects, int numRects)
{
	__try
	{
		return ApplyLUT_impl(cOverlayContext, swapChain, rects, numRects);
	}
	__except (EXCEPTION_EXECUTE_HANDLER)
	{
		LOG_ONLY_ONCE("ApplyLUT: access violation caught, frame skipped")
		return false;
	}
}

bool ApplyLUTDirect(void* cOverlayContext, ID3D11Texture2D* backBuffer, struct tagRECT* rects, int numRects)
{
	__try
	{
		return ApplyLUTDirect_impl(cOverlayContext, backBuffer, rects, numRects);
	}
	__except (EXCEPTION_EXECUTE_HANDLER)
	{
		LOG_ONLY_ONCE("ApplyLUTDirect: access violation caught, frame skipped")
		return false;
	}
}

typedef struct rectVec
{
	struct tagRECT* start;
	struct tagRECT* end;
	struct tagRECT* cap;
} rectVec;

typedef long (COverlayContext_Present_t)(void*, void*, unsigned int, rectVec*, unsigned int, bool);
typedef long long (COverlayContext_Present_24h2_t)(void*, void*, unsigned int, rectVec*, int, void*, bool);



static ID3D11Texture2D* GetBackBuffer_25H2(void* overlaySwapChain)
{
	__try
	{
		if (!overlaySwapChain) return NULL;

		void** vt = *(void***)overlaySwapChain;
		if (!vt) return NULL;

		typedef void* (__fastcall *VirtFunc)(void*);

		VirtFunc func1 = (VirtFunc)vt[24];
		if (!func1) return NULL;

		void* r1 = func1(overlaySwapChain);
		if (!r1) return NULL;

		void** vt2 = *(void***)r1;
		if (!vt2) return NULL;

		VirtFunc func2 = (VirtFunc)vt2[19];
		if (!func2) return NULL;

		void* r2 = func2(r1);
		if (!r2) return NULL;

		ID3D11Texture2D* tex = NULL;
		HRESULT hr = ((IUnknown*)r2)->QueryInterface(IID_ID3D11Texture2D, (void**)&tex);
		if (FAILED(hr) || !tex) return NULL;

		LOG_ONLY_ONCE("25H2: Got texture via overlaySwapChain->vt[24]()->vt2[19]()->QI")
		return tex;
	}
	__except (EXCEPTION_EXECUTE_HANDLER)
	{
		return NULL;
	}
}

COverlayContext_Present_t* COverlayContext_Present_orig = NULL;
COverlayContext_Present_t* COverlayContext_Present_real_orig = NULL;

COverlayContext_Present_24h2_t* COverlayContext_Present_orig_24h2 = NULL;
COverlayContext_Present_24h2_t* COverlayContext_Present_real_orig_24h2 = NULL;

// Present hook body, kept as its own function so it can be wrapped in SEH:
// an access violation inside DWM must skip the frame, not kill the compositor.
static void ApplyLUTInPresent_24h2(void* self, void* overlaySwapChain, rectVec* rectVec)
{
	ApplyPendingReload();
	SrwSharedGuard lutsGuard(&g_lutsLock);
	if (!rectVec || !rectVec->start)
	{
		LOG_ONLY_ONCE("Present hook: no dirty rects, skipping")
		return;
	}

	if (ReadContextPointer(self) == NULL)
	{
		LOG_ONLY_ONCE("Present hook: context has no real object, skipping")
		return;
	}

	LOG_ONLY_ONCE("I am inside COverlayContext::Present hook inside the main if condition")
	std::stringstream overlay_swapchain_message;
	overlay_swapchain_message << "OverlaySwapChain address: 0x" << std::hex << overlaySwapChain
		<< " -- windows 11 25h2: " << isWindows11_25h2
		<< " -- windows 11 24h2: " << isWindows11_24h2
		<< " -- " << "windows 11: " << isWindows11;
	LOG_ONLY_ONCE(overlay_swapchain_message.str().c_str())

	if (isWindows11_25h2)
	{
		bool success = false;

		ID3D11Texture2D* backBuffer = GetBackBuffer_25H2(overlaySwapChain);
		if (backBuffer)
		{
			if (ApplyLUTDirect(self, backBuffer, rectVec->start, rectVec->end - rectVec->start))
			{
				SetLUTActive(self);
				success = true;
			}
			backBuffer->Release();
		}

		// [LutSwitch] image obtenue mais pas appliquée = cet écran n'a pas de LUT (ou rendu refusé) : PAS de recherche
		// de repli. Avant, chaque écran sans LUT (le LG en mode base GPU) relançait toutes les 5 s une recherche à l'aveugle ;
		// un faux pointeur y plantait pendant que g_deviceMutex était pris, le verrou restait pris et plus aucune LUT
		// (C49, Elgato) ne s'appliquait jusqu'à la fin de session (constaté le 10/12/2026 : « resource deadlock »).
		if (!success && backBuffer == NULL)
		{
			if (g_DynamicSwapChainOffset != -1)
			{
				IDXGISwapChain* swapChain = *(IDXGISwapChain**)((unsigned char*)overlaySwapChain + g_DynamicSwapChainOffset);
				if (swapChain != NULL && !IsBadReadPtr(swapChain, 8))
				{
					if (ApplyLUT(self, swapChain, rectVec->start, rectVec->end - rectVec->start))
					{
						SetLUTActive(self);
						success = true;
					}
				}
			}

			// [valentin-fix] la recherche à l'aveugle (appels de méthodes sur des pointeurs
			// devinés + IsBadReadPtr) coûte cher et peut déstabiliser DWM : au plus une
			// tentative toutes les 5 s, et plus jamais une fois l'offset trouvé.
			static ULONGLONG s_lastBlindProbe = 0;
			ULONGLONG nowProbe = GetTickCount64();
			if (!success && g_DynamicSwapChainOffset == -1 && nowProbe - s_lastBlindProbe > 5000)
			{
				s_lastBlindProbe = nowProbe;
				LOG_ONLY_ONCE("valentin-fix: recherche swapchain a l'aveugle utilisee")
				for (int off = 0x80; off < 0x240; off += 8)
				{
					void* ptr = *(void**)((unsigned char*)overlaySwapChain + off);
					if (ptr != NULL && !IsBadReadPtr(ptr, 8))
					{
						void* vtable = *(void**)ptr;
						if (vtable != NULL)
						{
							// [LutSwitch] seulement un vrai IDXGISwapChain (QueryInterface), jamais un pointeur deviné tel quel
							IDXGISwapChain* swapChain = NULL;
							if (FAILED(((IUnknown*)ptr)->QueryInterface(__uuidof(IDXGISwapChain), (void**)&swapChain)) || swapChain == NULL) continue;
							bool okChain = swapChain == (IDXGISwapChain*)ptr;
							swapChain->Release();
							if (!okChain) continue;

							if (ApplyLUT(self, swapChain, rectVec->start, rectVec->end - rectVec->start))
							{
								g_DynamicSwapChainOffset = off;
								SetLUTActive(self);
								success = true;
								break;
							}
						}
					}
				}
			}
		}

		if (!success)
		{
			UnsetLUTActive(self);
		}
	}
	else
	{

	bool hwProtected = false;
	if (isWindows11_24h2)
		hwProtected = *((bool*)overlaySwapChain + IOverlaySwapChain_HardwareProtected_offset_w11_24h2);
	else if (isWindows11)
		hwProtected = *((bool*)overlaySwapChain + IOverlaySwapChain_HardwareProtected_offset_w11);
	else
		hwProtected = *((bool*)overlaySwapChain + IOverlaySwapChain_HardwareProtected_offset);

	if (hwProtected)
	{
		LOG_ONLY_ONCE("Hardware protected - unsetting LUT active")
		UnsetLUTActive(self);
	}
	else
	{
		IDXGISwapChain* swapChain = NULL;

		if (isWindows11_24h2)
		{
			LOG_ONLY_ONCE("Gathering IDXGISwapChain pointer")
			swapChain = *(IDXGISwapChain**)((unsigned char*)overlaySwapChain +
				IOverlaySwapChain_IDXGISwapChain_offset_w11_24h2);
		}
		else if (isWindows11)
		{
			LOG_ONLY_ONCE("Gathering IDXGISwapChain pointer")
			int sub_from_legacy_swapchain = *(int*)((unsigned char*)overlaySwapChain - 4);
			void* real_overlay_swap_chain = (unsigned char*)overlaySwapChain - sub_from_legacy_swapchain -
				0x1b0;
			swapChain = *(IDXGISwapChain**)((unsigned char*)real_overlay_swap_chain +
				IOverlaySwapChain_IDXGISwapChain_offset_w11);
		}
		else
		{
			swapChain = *(IDXGISwapChain**)((unsigned char*)overlaySwapChain +
				IOverlaySwapChain_IDXGISwapChain_offset);
		}

		if (swapChain != NULL && ApplyLUT(self, swapChain, rectVec->start, rectVec->end - rectVec->start))
		{
			LOG_ONLY_ONCE("Setting LUTactive")
			SetLUTActive(self);
		}
		else
		{
			LOG_ONLY_ONCE("Un-setting LUTactive")
			UnsetLUTActive(self);
		}
	}
	}
}

long long COverlayContext_Present_hook_24h2(void* self, void* overlaySwapChain, unsigned int a3, rectVec* rectVec,
	int a5, void* a6, bool a7)
{
	if (g_shuttingDown)
	{
		return COverlayContext_Present_orig_24h2(self, overlaySwapChain, a3, rectVec, a5, a6, a7);
	}

	if (_ReturnAddress() < (void*)COverlayContext_Present_real_orig_24h2 || isWindows11_24h2 || isWindows11_25h2)
	{
		__try
		{
			ApplyLUTInPresent_24h2(self, overlaySwapChain, rectVec);
		}
		__except (EXCEPTION_EXECUTE_HANDLER)
		{
			LOG_ONLY_ONCE("Present hook: access violation caught, frame skipped")
		}
	}

	return COverlayContext_Present_orig_24h2(self, overlaySwapChain, a3, rectVec, a5, a6, a7);
}


long COverlayContext_Present_hook(void* self, void* overlaySwapChain, unsigned int a3, rectVec* rectVec,
                                  unsigned int a5, bool a6)
{
	if (g_shuttingDown)
	{
		return COverlayContext_Present_orig(self, overlaySwapChain, a3, rectVec, a5, a6);
	}

	if (ReadContextPointer(self) == NULL)
	{
		LOG_ONLY_ONCE("Present hook: context has no real object, skipping")
		return COverlayContext_Present_orig(self, overlaySwapChain, a3, rectVec, a5, a6);
	}

	if (_ReturnAddress() < (void*)COverlayContext_Present_real_orig)
	{
		LOG_ONLY_ONCE("I am inside COverlayContext::Present hook inside the main if condition")

		bool hwProtected = false;
		if (isWindows11)
			hwProtected = *((bool*)overlaySwapChain + IOverlaySwapChain_HardwareProtected_offset_w11);
		else
			hwProtected = *((bool*)overlaySwapChain + IOverlaySwapChain_HardwareProtected_offset);

		if (hwProtected)
		{
			LOG_ONLY_ONCE("Hardware protected - unsetting LUT active")
			UnsetLUTActive(self);
		}
		else
		{
			IDXGISwapChain* swapChain;

			if (isWindows11)
			{
				LOG_ONLY_ONCE("Gathering IDXGISwapChain pointer")
				int sub_from_legacy_swapchain = *(int*)((unsigned char*)overlaySwapChain - 4);
				void* real_overlay_swap_chain = (unsigned char*)overlaySwapChain - sub_from_legacy_swapchain -
					0x1b0;
				swapChain = *(IDXGISwapChain**)((unsigned char*)real_overlay_swap_chain +
					IOverlaySwapChain_IDXGISwapChain_offset_w11);
			}
			else
			{
				swapChain = *(IDXGISwapChain**)((unsigned char*)overlaySwapChain +
					IOverlaySwapChain_IDXGISwapChain_offset);
			}

			if (ApplyLUT(self, swapChain, rectVec->start, rectVec->end - rectVec->start))
			{
				LOG_ONLY_ONCE("Setting LUTactive")
				SetLUTActive(self);
			}
			else
			{
				LOG_ONLY_ONCE("Un-setting LUTactive")
				UnsetLUTActive(self);
			}
		}
	}

	return COverlayContext_Present_orig(self, overlaySwapChain, a3, rectVec, a5, a6);
}

typedef bool (CWindowContext_IsCandidateDirectFlipCompatible_t)(void*, void*, bool);
CWindowContext_IsCandidateDirectFlipCompatible_t* CWindowContext_IsCandidateDirectFlipCompatible_orig = NULL;

bool CWindowContext_IsCandidateDirectFlipCompatible_hook(void* self, void* a2, bool a3)
{
	if (g_shuttingDown)
	{
		return CWindowContext_IsCandidateDirectFlipCompatible_orig(self, a2, a3);
	}
	if (g_forceComposition && numLuts > 0)
	{
		return false;
	}
	return CWindowContext_IsCandidateDirectFlipCompatible_orig(self, a2, a3);
}

typedef bool (CCompSwapChain_IsCandidateDirectFlipCompatible_t)(void*, void*, bool);
CCompSwapChain_IsCandidateDirectFlipCompatible_t* CCompSwapChain_IsCandidateDirectFlipCompatible_orig = NULL;

bool CCompSwapChain_IsCandidateDirectFlipCompatible_hook(void* self, void* a2, bool a3)
{
	if (g_shuttingDown)
	{
		return CCompSwapChain_IsCandidateDirectFlipCompatible_orig(self, a2, a3);
	}
	if (g_forceComposition && numLuts > 0)
	{
		return false;
	}
	return CCompSwapChain_IsCandidateDirectFlipCompatible_orig(self, a2, a3);
}

typedef bool (CCompVisual_IsCandidateForPromotion_t)(void*, void*, void*);
CCompVisual_IsCandidateForPromotion_t* CCompVisual_IsCandidateForPromotion_orig = NULL;

bool CCompVisual_IsCandidateForPromotion_hook(void* self, void* a2, void* a3)
{
	if (g_shuttingDown)
	{
		return CCompVisual_IsCandidateForPromotion_orig(self, a2, a3);
	}
	if (g_forceComposition && numLuts > 0)
	{
		return false;
	}
	return CCompVisual_IsCandidateForPromotion_orig(self, a2, a3);
}

typedef bool (CCompSwapChain_IsCandidateIndependentFlipCompatible_t)(void*);
CCompSwapChain_IsCandidateIndependentFlipCompatible_t* CCompSwapChain_IsCandidateIndependentFlipCompatible_orig = NULL;

bool CCompSwapChain_IsCandidateIndependentFlipCompatible_hook(void* self)
{
	if (g_shuttingDown)
	{
		return CCompSwapChain_IsCandidateIndependentFlipCompatible_orig(self);
	}
	if (g_forceComposition && numLuts > 0)
	{
		return false;
	}
	return CCompSwapChain_IsCandidateIndependentFlipCompatible_orig(self);
}

typedef bool (COverlayContext_IsCandidateDirectFlipCompatible_t)(void*, void*, void*, void*, int, unsigned int, bool, bool);

typedef bool (COverlayContext_IsCandidateDirectFlipCompatible_24h2_t)(void*, void*, void*, void*, unsigned int, bool);

COverlayContext_IsCandidateDirectFlipCompatible_t* COverlayContext_IsCandidateDirectFlipCompatible_orig;
COverlayContext_IsCandidateDirectFlipCompatible_24h2_t* COverlayContext_IsCandidateDirectFlipCompatible_orig_24h2;

bool COverlayContext_IsCandidateDirectFlipCompatible_hook_24h2(void* self, void* a2, void* a3, void* a4, unsigned int a5,
	bool a6)
{
	if (g_shuttingDown)
	{
		return COverlayContext_IsCandidateDirectFlipCompatible_orig_24h2(self, a2, a3, a4, a5, a6);
	}
	if (ShouldBlockFlip(self))
	{
		return false;
	}
	return COverlayContext_IsCandidateDirectFlipCompatible_orig_24h2(self, a2, a3, a4, a5, a6);
}

bool COverlayContext_IsCandidateDirectFlipCompatible_hook(void* self, void* a2, void* a3, void* a4, int a5,
                                                          unsigned int a6, bool a7, bool a8)
{
	if (g_shuttingDown)
	{
		return COverlayContext_IsCandidateDirectFlipCompatible_orig(self, a2, a3, a4, a5, a6, a7, a8);
	}
	if (ShouldBlockFlip(self))
	{
		return false;
	}
	return COverlayContext_IsCandidateDirectFlipCompatible_orig(self, a2, a3, a4, a5, a6, a7, a8);
}

typedef bool (COverlayContext_OverlaysEnabled_t)(void*);

COverlayContext_OverlaysEnabled_t* COverlayContext_OverlaysEnabled_orig  = NULL;

// [LutSwitch] nombre de hooks de décision de flip installés (CWindowContext, CCompSwapChain x2, CCompVisual).
// 0 = seul COverlayContext est accroché : la composition forcée peut ne pas tenir (STATUS « flips=0 »).
static volatile LONG g_flipHooks = 0;
static int g_directFlipFound = 0;

// [LutSwitch] Après MH_Uninitialize, les pointeurs *_orig désignent des trampolines MinHook libérés.
// Sans remise à zéro, une réinjection dans un DWM où le module est resté chargé (« dormant ») sautait
// la recherche des motifs et accrochait ces trampolines : aucun hook actif (ni LUT ni composition forcée).
static void ResetHookTargets()
{
	COverlayContext_Present_orig = NULL;
	COverlayContext_Present_real_orig = NULL;
	COverlayContext_Present_orig_24h2 = NULL;
	COverlayContext_Present_real_orig_24h2 = NULL;
	CWindowContext_IsCandidateDirectFlipCompatible_orig = NULL;
	CCompSwapChain_IsCandidateDirectFlipCompatible_orig = NULL;
	CCompVisual_IsCandidateForPromotion_orig = NULL;
	CCompSwapChain_IsCandidateIndependentFlipCompatible_orig = NULL;
	COverlayContext_IsCandidateDirectFlipCompatible_orig = NULL;
	COverlayContext_IsCandidateDirectFlipCompatible_orig_24h2 = NULL;
	COverlayContext_OverlaysEnabled_orig = NULL;
	g_pOverlayTestMode = NULL;
	g_directFlipFound = 0;
	InterlockedExchange(&g_flipHooks, 0);
}

bool COverlayContext_OverlaysEnabled_hook(void* self)
{
	if (g_shuttingDown)
	{
		return COverlayContext_OverlaysEnabled_orig(self);
	}
	if (g_forceComposition && IsLUTActive(self))
	{
		return false;
	}
	return COverlayContext_OverlaysEnabled_orig(self);
}

static bool ShouldBlockFlip(void* context)
{
	if (numLuts <= 0) return false;
	int state = ContextLutState(context);
	if (state == 2) return true;   // écran réglé « jeux composés »
	if (state == 3) return false;  // écran réglé « bureau seulement »
	if (!g_forceComposition) return g_anyLutForced && state == -1; // contexte pas encore classé : prudence
	if (IsLUTActive(context)) return true;
	// écran avec LUT : on bloque ; écran sans LUT : on laisse le flip natif ;
	// contexte jamais vu : on bloque par prudence (il sera classé à sa 1re présentation).
	return state != 0;
}

static DWORD RunDwmInit()
{
	{
		char markerPath[MAX_PATH] = {};
		ExpandEnvironmentStringsA(FORCE_COMPOSITION_MARKER, markerPath, sizeof(markerPath));
		g_forceComposition = MarkerFileExists(markerPath);
		LOG_ONLY_ONCE(g_forceComposition ? "valentin-fix: force_composition ON (ancien comportement)" : "valentin-fix: flips natifs autorises (jeux non composes)")
	}
	if (g_initialized)
	{
		return 0;
	}
	InterlockedExchange(&g_shuttingDown, 0);
	InterlockedExchange(&g_shutdownDone, 0);
	{
			HMODULE dwmcore = GetModuleHandle(L"dwmcore.dll");
			if (dwmcore == NULL)
			{
				LOG_ONLY_ONCE("DwmLutInitialize: dwmcore.dll not loaded")
				return 1;
			}
			MODULEINFO moduleInfo = {};
			if (!GetModuleInformation(GetCurrentProcess(), dwmcore, &moduleInfo, sizeof moduleInfo))
			{
				LOG_ONLY_ONCE("DwmLutInitialize: GetModuleInformation failed")
				return 1;
			}

			{
				char modulePath[MAX_PATH] = {};
				GetModuleFileNameA(dwmcore, modulePath, MAX_PATH);
				char moduleLine[512];
				sprintf_s(moduleLine, "dwmcore: %s base=0x%llX size=0x%X", modulePath,
					(unsigned long long)(UINT_PTR)dwmcore, moduleInfo.SizeOfImage);
				log_to_file(moduleLine);

				DumpModuleIfRequested(dwmcore, &moduleInfo);
				if (MarkerFileExists("C:\\DWMLOG\\crashlog.on"))
				{
					SetUnhandledExceptionFilter(CrashLogFilter);
					log_to_file("Crash logger armed");
				}
			}

			OSVERSIONINFOEX versionInfo;
			ZeroMemory(&versionInfo, sizeof OSVERSIONINFOEX);
			versionInfo.dwOSVersionInfoSize = sizeof OSVERSIONINFOEX;
			versionInfo.dwBuildNumber = 22000;


			OSVERSIONINFOEX versionInfo24h2;
			ZeroMemory(&versionInfo24h2, sizeof OSVERSIONINFOEX);
			versionInfo24h2.dwOSVersionInfoSize = sizeof OSVERSIONINFOEX;
			versionInfo24h2.dwBuildNumber = 26100;


			OSVERSIONINFOEX versionInfo25h2;
			ZeroMemory(&versionInfo25h2, sizeof OSVERSIONINFOEX);
			versionInfo25h2.dwOSVersionInfoSize = sizeof OSVERSIONINFOEX;
			versionInfo25h2.dwBuildNumber = 26200;


			ULONGLONG dwlConditionMask = 0;
			VER_SET_CONDITION(dwlConditionMask, VER_BUILDNUMBER, VER_GREATER_EQUAL);

			OSVERSIONINFOEX versionInfo23h2;
			ZeroMemory(&versionInfo23h2, sizeof OSVERSIONINFOEX);
			versionInfo23h2.dwOSVersionInfoSize = sizeof OSVERSIONINFOEX;
			versionInfo23h2.dwBuildNumber = 22621;

			if (VerifyVersionInfo(&versionInfo25h2, VER_BUILDNUMBER, dwlConditionMask))
			{
				isWindows11_25h2 = true;
			}
			else if (VerifyVersionInfo(&versionInfo24h2, VER_BUILDNUMBER, dwlConditionMask))
			{
				isWindows11_24h2 = true;
			}
			else if (VerifyVersionInfo(&versionInfo23h2, VER_BUILDNUMBER, dwlConditionMask))
			{
				isWindows11_23h2 = true;
				isWindows11 = true;
			}
			else if (VerifyVersionInfo(&versionInfo, VER_BUILDNUMBER, dwlConditionMask))
			{
				isWindows11 = true;
			}
			else
			{
				isWindows11 = false;
			}

			if (isWindows11_25h2)
			{
				for (size_t i = 0; i <= moduleInfo.SizeOfImage - sizeof COverlayContext_OverlaysEnabled_bytes_w11_25h2; i++)
				{
					unsigned char* address = (unsigned char*)dwmcore + i;
					if (!COverlayContext_Present_orig_24h2 && ((sizeof COverlayContext_Present_bytes_w11_25h2 <= moduleInfo.
						SizeOfImage - i && !aob_match_inverse(address, COverlayContext_Present_bytes_w11_25h2,
							sizeof COverlayContext_Present_bytes_w11_25h2))
						|| (sizeof COverlayContext_Present_bytes_w11_25h2b <= moduleInfo.SizeOfImage - i &&
							!aob_match_inverse(address, COverlayContext_Present_bytes_w11_25h2b,
								sizeof COverlayContext_Present_bytes_w11_25h2b))))
					{
						COverlayContext_Present_orig_24h2 = (COverlayContext_Present_24h2_t*)address;
						COverlayContext_Present_real_orig_24h2 = COverlayContext_Present_orig_24h2;
					}
					else if (!COverlayContext_IsCandidateDirectFlipCompatible_orig_24h2 && sizeof COverlayContext_IsCandidateDirectFlipCompatible_bytes_w11_25h2 <= moduleInfo.SizeOfImage - i && !aob_match_inverse(address, COverlayContext_IsCandidateDirectFlipCompatible_bytes_w11_25h2, sizeof COverlayContext_IsCandidateDirectFlipCompatible_bytes_w11_25h2))
					{
						COverlayContext_IsCandidateDirectFlipCompatible_orig_24h2 = (COverlayContext_IsCandidateDirectFlipCompatible_24h2_t*)address;
					}
					else if (!CWindowContext_IsCandidateDirectFlipCompatible_orig && sizeof CWindowContext_IsCandidateDirectFlipCompatible_bytes_w11_25h2
						<= moduleInfo.SizeOfImage - i && !aob_match_inverse(
							address, CWindowContext_IsCandidateDirectFlipCompatible_bytes_w11_25h2,
							sizeof CWindowContext_IsCandidateDirectFlipCompatible_bytes_w11_25h2))
					{
						CWindowContext_IsCandidateDirectFlipCompatible_orig = (CWindowContext_IsCandidateDirectFlipCompatible_t*)address;
					}
					else if (!CCompSwapChain_IsCandidateDirectFlipCompatible_orig && sizeof CCompSwapChain_IsCandidateDirectFlipCompatible_bytes_w11_25h2
						<= moduleInfo.SizeOfImage - i && !aob_match_inverse(
							address, CCompSwapChain_IsCandidateDirectFlipCompatible_bytes_w11_25h2,
							sizeof CCompSwapChain_IsCandidateDirectFlipCompatible_bytes_w11_25h2))
					{
						CCompSwapChain_IsCandidateDirectFlipCompatible_orig = (CCompSwapChain_IsCandidateDirectFlipCompatible_t*)address;
					}
					else if (!CCompVisual_IsCandidateForPromotion_orig && sizeof CCompVisual_IsCandidateForPromotion_bytes_w11_25h2
						<= moduleInfo.SizeOfImage - i && !aob_match_inverse(
							address, CCompVisual_IsCandidateForPromotion_bytes_w11_25h2,
							sizeof CCompVisual_IsCandidateForPromotion_bytes_w11_25h2))
					{
						CCompVisual_IsCandidateForPromotion_orig = (CCompVisual_IsCandidateForPromotion_t*)address;
					}
					else if (!COverlayContext_OverlaysEnabled_orig && sizeof COverlayContext_OverlaysEnabled_bytes_w11_25h2
						<= moduleInfo.SizeOfImage - i && !aob_match_inverse(
							address, COverlayContext_OverlaysEnabled_bytes_w11_25h2,
							sizeof COverlayContext_OverlaysEnabled_bytes_w11_25h2))
					{
						COverlayContext_OverlaysEnabled_orig = (COverlayContext_OverlaysEnabled_t*)address;




						int rip_offset = *(int*)(address + 2);
						g_pOverlayTestMode = (int*)(address + 7 + rip_offset);

						// NOTE: the old "48 8D 05 within 500 bytes" heuristic used to hook
						// CCompSwapChain::IsCandidateIndependentFlipCompatible on 26200.
						// That symbol does not exist in 26100.9xxx/26300 (DWM refactor), so the
						// heuristic hooked a random `lea rax,[rip+x]` mid-function and corrupted
						// the compositor. Only hook what is verified to be a real function.
					}
					if (COverlayContext_Present_orig_24h2 && COverlayContext_IsCandidateDirectFlipCompatible_orig_24h2 &&
						COverlayContext_OverlaysEnabled_orig)
					{
						break;
					}
				}
			}
			else if (isWindows11_24h2)
			{
				for (size_t i = 0; i <= moduleInfo.SizeOfImage - sizeof COverlayContext_OverlaysEnabled_bytes_relative_w11_24h2; i++)
				{
					unsigned char* address = (unsigned char*)dwmcore + i;
					if (!COverlayContext_Present_orig && sizeof COverlayContext_Present_bytes_w11_24h2 <= moduleInfo.
						SizeOfImage - i && !aob_match_inverse(address, COverlayContext_Present_bytes_w11_24h2,
							sizeof COverlayContext_Present_bytes_w11_24h2))
					{
						COverlayContext_Present_orig_24h2 = (COverlayContext_Present_24h2_t*)address;
						COverlayContext_Present_real_orig_24h2 = COverlayContext_Present_orig_24h2;
					}
					else if (!COverlayContext_IsCandidateDirectFlipCompatible_orig && sizeof
						COverlayContext_IsCandidateDirectFlipCompatible_bytes_w11_24h2 <= moduleInfo.SizeOfImage - i && !
						aob_match_inverse(
							address, COverlayContext_IsCandidateDirectFlipCompatible_bytes_w11_24h2,
							sizeof COverlayContext_IsCandidateDirectFlipCompatible_bytes_w11_24h2))
					{
						COverlayContext_IsCandidateDirectFlipCompatible_orig_24h2 = (
							COverlayContext_IsCandidateDirectFlipCompatible_24h2_t*)address;
					}
					else if (!COverlayContext_OverlaysEnabled_orig && sizeof COverlayContext_OverlaysEnabled_bytes_relative_w11_24h2
						<= moduleInfo.SizeOfImage - i && !aob_match_inverse(
							address, COverlayContext_OverlaysEnabled_bytes_relative_w11_24h2,
							sizeof COverlayContext_OverlaysEnabled_bytes_relative_w11_24h2))
					{


						COverlayContext_OverlaysEnabled_orig = (COverlayContext_OverlaysEnabled_t*)get_relative_address(address, 1, 5);
					}
					if (COverlayContext_Present_orig && COverlayContext_IsCandidateDirectFlipCompatible_orig &&
						COverlayContext_OverlaysEnabled_orig)
					{
						break;
					}
				}
			}
			else if (isWindows11)
			{
				for (size_t i = 0; i <= moduleInfo.SizeOfImage - sizeof COverlayContext_OverlaysEnabled_bytes_w11; i++)
				{
					unsigned char* address = (unsigned char*)dwmcore + i;
					if (!COverlayContext_Present_orig && sizeof COverlayContext_Present_bytes_w11 <= moduleInfo.
						SizeOfImage - i && !aob_match_inverse(address, COverlayContext_Present_bytes_w11,
						                                      sizeof COverlayContext_Present_bytes_w11))
					{
						COverlayContext_Present_orig = (COverlayContext_Present_t*)address;
						COverlayContext_Present_real_orig = COverlayContext_Present_orig;
					}
					else if (!COverlayContext_IsCandidateDirectFlipCompatible_orig && sizeof
						COverlayContext_IsCandidateDirectFlipCompatible_bytes_w11 <= moduleInfo.SizeOfImage - i && !
						aob_match_inverse(
							address, COverlayContext_IsCandidateDirectFlipCompatible_bytes_w11,
							sizeof COverlayContext_IsCandidateDirectFlipCompatible_bytes_w11))
					{
						COverlayContext_IsCandidateDirectFlipCompatible_orig = (
							COverlayContext_IsCandidateDirectFlipCompatible_t*)address;
					}
					else if (!COverlayContext_OverlaysEnabled_orig && sizeof COverlayContext_OverlaysEnabled_bytes_w11
						<= moduleInfo.SizeOfImage - i && !aob_match_inverse(
							address, COverlayContext_OverlaysEnabled_bytes_w11,
							sizeof COverlayContext_OverlaysEnabled_bytes_w11))
					{
						COverlayContext_OverlaysEnabled_orig = (COverlayContext_OverlaysEnabled_t*)address;

						
						int rip_offset = *(int*)(address + 2);
						g_pOverlayTestMode = (int*)(address + 7 + rip_offset);
					}
					if (COverlayContext_Present_orig && COverlayContext_IsCandidateDirectFlipCompatible_orig &&
						COverlayContext_OverlaysEnabled_orig)
					{
						break;
					}
				}

				DWORD rev;
				DWORD revSize = sizeof(rev);
				RegGetValueA(HKEY_LOCAL_MACHINE, "SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion", "UBR", RRF_RT_DWORD,
				             NULL, &rev, &revSize);
			}
			else
			{
				for (size_t i = 0; i <= moduleInfo.SizeOfImage - sizeof(COverlayContext_Present_bytes); i++)
				{
					unsigned char* address = (unsigned char*)dwmcore + i;
					if (!COverlayContext_Present_orig && !memcmp(address, COverlayContext_Present_bytes,
					                                             sizeof(COverlayContext_Present_bytes)))
					{
						COverlayContext_Present_orig = (COverlayContext_Present_t*)address;
						COverlayContext_Present_real_orig = COverlayContext_Present_orig;
					}
					else if (!COverlayContext_IsCandidateDirectFlipCompatible_orig && !memcmp(
						address, COverlayContext_IsCandidateDirectFlipCompatible_bytes,
						sizeof(COverlayContext_IsCandidateDirectFlipCompatible_bytes)))
					{
						g_directFlipFound++;
						if (g_directFlipFound == 2)
						{
							COverlayContext_IsCandidateDirectFlipCompatible_orig = (
								COverlayContext_IsCandidateDirectFlipCompatible_t*)(address - 0xa);
						}
					}
					else if (!COverlayContext_OverlaysEnabled_orig && !memcmp(
						address, COverlayContext_OverlaysEnabled_bytes, sizeof(COverlayContext_OverlaysEnabled_bytes)))
					{
						COverlayContext_OverlaysEnabled_orig = (COverlayContext_OverlaysEnabled_t*)(address - 0x7);
						
						
						int rip_offset = *(int*)(address - 5);
						g_pOverlayTestMode = (int*)(address + rip_offset);
					}
					if (COverlayContext_Present_orig && COverlayContext_IsCandidateDirectFlipCompatible_orig &&
						COverlayContext_OverlaysEnabled_orig)
					{
						break;
					}
				}
			}

			char lutFolderPath[MAX_PATH];
			ExpandEnvironmentStringsA(LUT_FOLDER, lutFolderPath, sizeof(lutFolderPath));
			if (!AddLUTs(lutFolderPath))
			{
				LOG_ONLY_ONCE("AddLUTs failed: no valid LUT in the staging folder")
				return 1;
			}
			if ((COverlayContext_Present_orig && COverlayContext_IsCandidateDirectFlipCompatible_orig &&
				COverlayContext_OverlaysEnabled_orig) ||
				(COverlayContext_Present_orig_24h2 && COverlayContext_IsCandidateDirectFlipCompatible_orig_24h2 && COverlayContext_OverlaysEnabled_orig) && numLuts != 0)

			{
				if (MH_Initialize() != MH_OK)
				{
					LOG_ONLY_ONCE("MH_Initialize failed")
					return 1;
				}
				if (!isWindows11_24h2 && !isWindows11_25h2)
					MH_CreateHook((PVOID)COverlayContext_Present_orig, (PVOID)COverlayContext_Present_hook,
								  (PVOID*)&COverlayContext_Present_orig);
				else
					MH_CreateHook((PVOID)COverlayContext_Present_orig_24h2, (PVOID)COverlayContext_Present_hook_24h2,
						(PVOID*)&COverlayContext_Present_orig_24h2);

				if (!isWindows11_24h2 && !isWindows11_25h2)
					MH_CreateHook((PVOID)COverlayContext_IsCandidateDirectFlipCompatible_orig,
								  (PVOID)COverlayContext_IsCandidateDirectFlipCompatible_hook,
								  (PVOID*)&COverlayContext_IsCandidateDirectFlipCompatible_orig);
				else
					MH_CreateHook((PVOID)COverlayContext_IsCandidateDirectFlipCompatible_orig_24h2,
						(PVOID)COverlayContext_IsCandidateDirectFlipCompatible_hook_24h2,
						(PVOID*)&COverlayContext_IsCandidateDirectFlipCompatible_orig_24h2);

				if (CWindowContext_IsCandidateDirectFlipCompatible_orig)
				{
					MH_CreateHook((PVOID)CWindowContext_IsCandidateDirectFlipCompatible_orig,
						(PVOID)CWindowContext_IsCandidateDirectFlipCompatible_hook,
						(PVOID*)&CWindowContext_IsCandidateDirectFlipCompatible_orig);
					InterlockedIncrement(&g_flipHooks);
					LOG_ONLY_ONCE("Hooked CWindowContext::IsCandidateDirectFlipCompatible")
				}
				else {
					LOG_ONLY_ONCE("FAILED to find CWindowContext::IsCandidateDirectFlipCompatible")
				}

				if (CCompSwapChain_IsCandidateIndependentFlipCompatible_orig)
				{
					MH_CreateHook((PVOID)CCompSwapChain_IsCandidateIndependentFlipCompatible_orig,
						(PVOID)CCompSwapChain_IsCandidateIndependentFlipCompatible_hook,
						(PVOID*)&CCompSwapChain_IsCandidateIndependentFlipCompatible_orig);
					InterlockedIncrement(&g_flipHooks);
					LOG_ONLY_ONCE("Hooked CCompSwapChain::IsCandidateIndependentFlipCompatible")
				}
				else {
					LOG_ONLY_ONCE("FAILED to find CCompSwapChain::IsCandidateIndependentFlipCompatible")
				}

				if (CCompSwapChain_IsCandidateDirectFlipCompatible_orig)
				{
					MH_CreateHook((PVOID)CCompSwapChain_IsCandidateDirectFlipCompatible_orig,
						(PVOID)CCompSwapChain_IsCandidateDirectFlipCompatible_hook,
						(PVOID*)&CCompSwapChain_IsCandidateDirectFlipCompatible_orig);
					InterlockedIncrement(&g_flipHooks);
					LOG_ONLY_ONCE("Hooked CCompSwapChain::IsCandidateDirectFlipCompatible")
				}
				else {
					LOG_ONLY_ONCE("FAILED to find CCompSwapChain::IsCandidateDirectFlipCompatible")
				}

				if (CCompVisual_IsCandidateForPromotion_orig)
				{
					MH_CreateHook((PVOID)CCompVisual_IsCandidateForPromotion_orig,
						(PVOID)CCompVisual_IsCandidateForPromotion_hook,
						(PVOID*)&CCompVisual_IsCandidateForPromotion_orig);
					InterlockedIncrement(&g_flipHooks);
					LOG_ONLY_ONCE("Hooked CCompVisual::IsCandidateForPromotion")
				}
				else {
					LOG_ONLY_ONCE("FAILED to find CCompVisual::IsCandidateForPromotion")
				}

				if ((g_forceComposition || g_anyLutForced) && g_pOverlayTestMode != NULL)
				{
					ApplyOverlayTestMode(true);
					LOG_ONLY_ONCE("SUCCESS: Forced OverlayTestMode to 5")
				}
				else {
					LOG_ONLY_ONCE("FAILED to find g_pOverlayTestMode")
				}

				if (isWindows11_25h2)
				{
					// On 25H2 OverlaysEnabled is a tiny leaf:
					//   cmp [OverlayTestMode], 5 / je ret0
					//   cmp [rcx+0x28], 1 / seta al / ret
					// DWM's caller keeps the context in rcx across that call,
					// and the original never touches rcx. A C hook clobbers
					// it, and DWM then calls GetDeviceClipBox with NULL and
					// dies at dwmcore+0x93F8E. OverlayTestMode=5 already makes
					// the original return false, so leave it unhooked.
					LOG_ONLY_ONCE("25H2: OverlaysEnabled not hooked (OverlayTestMode=5 covers it)")
				}
				else
				{
					MH_CreateHook((PVOID)COverlayContext_OverlaysEnabled_orig, (PVOID)COverlayContext_OverlaysEnabled_hook,
					              (PVOID*)&COverlayContext_OverlaysEnabled_orig);
				}
				if (MH_EnableHook(MH_ALL_HOOKS) != MH_OK)
				{
					LOG_ONLY_ONCE("MH_EnableHook failed")
					MH_Uninitialize();
					return 1;
				}
				LOG_ONLY_ONCE("DWM HOOK DLL INITIALIZATION. START LOGGING")


				if ((g_forceComposition || g_anyLutForced) && g_pOverlayTestMode != NULL)
				{
					ApplyOverlayTestMode(true);
					LOG_ONLY_ONCE("Set OverlayTestMode global to 5 in DWM memory")
				}

				g_initialized = 1;
				return 0;
			}
			return 1;
	}
}

// ───────────────────────── [LutSwitch] IPC : pipe nommé ─────────────────────────
// Une commande texte par connexion, une réponse texte :
//   PING                 -> "OK lutswitch_dwm <version>"
//   STATUS               -> "OK version=<v> composition=<0|1> luts=<n> overlay=<OverlayTestMode|-1>"
//   COMPOSITION <0|1>    -> "OK composition=<0|1>"   (composition forcée à chaud, sans ré-injection)
// Accès réservé à SYSTEM et aux administrateurs (DACL), pas de client distant, une seule instance
// (FILE_FLAG_FIRST_PIPE_INSTANCE : un autre process ne peut pas usurper le nom).
// Le thread garde une référence sur la DLL (GetModuleHandleEx) et sort par FreeLibraryAndExitThread :
// un FreeLibrary sans DwmLutShutdown ne peut donc jamais décharger le code pendant qu'il tourne.
static HANDLE g_pipeThread = NULL;
static HANDLE g_pipeStop = NULL;

static void HandlePipeCommand(const char* cmd, char* reply, size_t replySize)
{
	int v = 0;
	if (strncmp(cmd, "PING", 4) == 0)
	{
		sprintf_s(reply, replySize, "OK lutswitch_dwm %s", LUTSWITCH_DWM_VERSION);
	}
	else if (strncmp(cmd, "STATUS", 6) == 0)
	{
		sprintf_s(reply, replySize, "OK version=%s composition=%d luts=%d overlay=%d flips=%ld gen=%ld",
			LUTSWITCH_DWM_VERSION, g_forceComposition ? 1 : 0, numLuts,
			g_pOverlayTestMode != NULL ? *g_pOverlayTestMode : -1, (long)g_flipHooks, (long)g_reloadGeneration);
	}
	else if (strncmp(cmd, "RELOAD", 6) == 0)
	{
		// Seulement avec le hook 24H2/25H2 (celui qui installe le rechargement) et moteur actif ; sinon le client ré-injecte.
		if (g_shuttingDown || !(isWindows11_24h2 || isWindows11_25h2) || COverlayContext_Present_orig_24h2 == NULL)
		{
			sprintf_s(reply, replySize, "ERR rechargement indisponible");
			return;
		}
		char folder[MAX_PATH];
		ExpandEnvironmentStringsA(LUT_FOLDER, folder, sizeof(folder));
		lutData* nl = NULL; int nn = 0; bool nf = false;
		if (!LoadLutFolder(folder, &nl, &nn, &nf))
		{
			sprintf_s(reply, replySize, "ERR LUT illisibles");
			return;
		}
		LONG gen = g_reloadGeneration;
		QueueLutReload(nl, nn, nf);
		// installé par le thread de rendu à la présentation suivante ; le client force un rafraîchissement sinon
		bool applied = false;
		for (int i = 0; i < 25 && !applied; i++) { Sleep(10); applied = g_reloadGeneration != gen; }
		sprintf_s(reply, replySize, "OK reload=%d applied=%d", nn, applied ? 1 : 0);
	}
	else if (sscanf_s(cmd, "COMPOSITION %d", &v) == 1)
	{
		bool force = v != 0;
		g_forceComposition = force;
		ApplyOverlayTestMode(force || g_anyLutForced);
		log_to_file(force ? "LutSwitch IPC: composition forcee ON" : "LutSwitch IPC: composition forcee OFF (flips natifs)");
		sprintf_s(reply, replySize, "OK composition=%d", force ? 1 : 0);
	}
	else
	{
		sprintf_s(reply, replySize, "ERR commande inconnue");
	}
}

// Attend la fin d'une E/S recouverte ; l'annule après timeoutMs. Renvoie vrai si elle a réussi.
static bool WaitOverlapped(HANDLE pipe, OVERLAPPED* ov, DWORD timeoutMs, DWORD* transferred)
{
	HANDLE handles[2] = { g_pipeStop, ov->hEvent };
	DWORD w = WaitForMultipleObjects(2, handles, FALSE, timeoutMs);
	if (w == WAIT_OBJECT_0 + 1)
	{
		return GetOverlappedResult(pipe, ov, transferred, FALSE) != 0;
	}
	CancelIo(pipe);
	GetOverlappedResult(pipe, ov, transferred, TRUE); // attendre l'annulation : ov et le tampon sont sur la pile
	return false;
}

static DWORD WINAPI PipeServerThread(LPVOID param)
{
	HMODULE self = (HMODULE)param;
	PSECURITY_DESCRIPTOR sd = NULL;
	if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(L"D:P(A;;GA;;;SY)(A;;GA;;;BA)", SDDL_REVISION_1, &sd, NULL))
	{
		log_to_file("LutSwitch IPC: descripteur de securite impossible, pipe desactive");
		FreeLibraryAndExitThread(self, 1);
	}
	SECURITY_ATTRIBUTES sa = { sizeof(sa), sd, FALSE };
	HANDLE ioEvent = CreateEventW(NULL, TRUE, FALSE, NULL);

	while (ioEvent != NULL && WaitForSingleObject(g_pipeStop, 0) != WAIT_OBJECT_0)
	{
		HANDLE pipe = CreateNamedPipeW(LUTSWITCH_PIPE_NAME,
			PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
			PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
			1, 512, 512, 0, &sa);
		if (pipe == INVALID_HANDLE_VALUE)
		{
			LOG_ONLY_ONCE("LutSwitch IPC: CreateNamedPipe a echoue (nouvel essai dans 2 s)")
			WaitForSingleObject(g_pipeStop, 2000);
			continue;
		}

		OVERLAPPED ov = {};
		ov.hEvent = ioEvent;
		ResetEvent(ioEvent);
		DWORD n = 0;
		bool connected = ConnectNamedPipe(pipe, &ov) != 0;
		DWORD err = connected ? ERROR_SUCCESS : GetLastError();
		if (err == ERROR_PIPE_CONNECTED) connected = true;
		else if (err == ERROR_IO_PENDING) connected = WaitOverlapped(pipe, &ov, INFINITE, &n);

		if (connected)
		{
			char buf[256] = {};
			OVERLAPPED rov = {};
			rov.hEvent = ioEvent;
			ResetEvent(ioEvent);
			bool got = ReadFile(pipe, buf, sizeof(buf) - 1, NULL, &rov) != 0 || GetLastError() == ERROR_IO_PENDING;
			if (got && WaitOverlapped(pipe, &rov, 2000, &n))
			{
				buf[n < sizeof(buf) ? n : sizeof(buf) - 1] = 0;
				for (char* p = buf; *p; p++) if (*p == '\r' || *p == '\n') { *p = 0; break; }
				char reply[256] = {};
				HandlePipeCommand(buf, reply, sizeof(reply));

				OVERLAPPED wov = {};
				wov.hEvent = ioEvent;
				ResetEvent(ioEvent);
				if (WriteFile(pipe, reply, (DWORD)strlen(reply), NULL, &wov) != 0 || GetLastError() == ERROR_IO_PENDING)
				{
					WaitOverlapped(pipe, &wov, 2000, &n);
				}
				// Laisser le client lire la réponse : on attend qu'il ferme (lecture -> ERROR_BROKEN_PIPE), 1 s max.
				char drain[16];
				OVERLAPPED dov = {};
				dov.hEvent = ioEvent;
				ResetEvent(ioEvent);
				if (ReadFile(pipe, drain, sizeof(drain), NULL, &dov) != 0 || GetLastError() == ERROR_IO_PENDING)
				{
					WaitOverlapped(pipe, &dov, 1000, &n);
				}
			}
		}
		DisconnectNamedPipe(pipe);
		CloseHandle(pipe);
	}

	if (ioEvent != NULL) CloseHandle(ioEvent);
	LocalFree(sd);
	FreeLibraryAndExitThread(self, 0);
}

static void StartPipeServer()
{
	if (g_pipeThread != NULL) return;
	HMODULE self = NULL;
	// +1 référence sur la DLL, rendue par FreeLibraryAndExitThread à la fin du thread.
	if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, (LPCWSTR)&StartPipeServer, &self)) return;
	if (g_pipeStop == NULL) g_pipeStop = CreateEventW(NULL, TRUE, FALSE, NULL);
	if (g_pipeStop == NULL) { FreeLibrary(self); return; }
	ResetEvent(g_pipeStop);
	g_pipeThread = CreateThread(NULL, 0, PipeServerThread, self, 0, NULL);
	if (g_pipeThread == NULL) FreeLibrary(self);
	else log_to_file("LutSwitch IPC: pipe \\\\.\\pipe\\LutSwitchDwm pret");
}

// canWait = faux sous le verrou du chargeur (DllMain) : on signale seulement.
static void StopPipeServer(bool canWait)
{
	if (g_pipeThread == NULL) return;
	SetEvent(g_pipeStop);
	if (canWait && WaitForSingleObject(g_pipeThread, 5000) == WAIT_OBJECT_0)
	{
		CloseHandle(g_pipeThread);
		g_pipeThread = NULL;
	}
}

static void ShutdownHooks(bool canWait)
{
	StopPipeServer(canWait);

	// Explicit uninject calls this before FreeLibrary, so cleanup happens
	// outside the loader lock. DllMain only reaches it as a fallback.
	if (InterlockedCompareExchange(&g_shutdownDone, 1, 0) != 0)
	{
		return;
	}

	InterlockedExchange(&g_shuttingDown, 1);
	InterlockedExchange(&g_initialized, 0);

	// [valentin-fix] on ne touche à OverlayTestMode que si on l'a modifié nous-mêmes
	if (g_pOverlayTestMode != NULL)
	{
		ApplyOverlayTestMode(false);
	}
	MH_Uninitialize();
	Sleep(100);
	UninitializeStuff();
	ResetHookTargets();
}

extern "C" __declspec(dllexport) DWORD WINAPI DwmLutInitialize(LPVOID)
{
	DWORD result = RunDwmInit();
	if (result == 0)
	{
		LOG_ONLY_ONCE("DwmLutInitialize: ready")
		StartPipeServer();
	}
	else
	{
		LOG_ONLY_ONCE("DwmLutInitialize: failed")
	}
	return result;
}

extern "C" __declspec(dllexport) DWORD WINAPI DwmLutShutdown(LPVOID)
{
	ShutdownHooks(true);
	return 0;
}

// [LutSwitch] permet à l'injecteur de vérifier qu'il parle bien à cette version.
extern "C" __declspec(dllexport) DWORD WINAPI LutSwitchDwmVersion(LPVOID)
{
	return 0x00020000; // 2.0
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD fdwReason, LPVOID lpReserved)
{
	switch (fdwReason)
	{
	case DLL_PROCESS_ATTACH:
		// Loader lock: no file I/O, allocations or MinHook here. The injector
		// calls DwmLutInitialize on a separate thread after LoadLibrary returns.
		DisableThreadLibraryCalls(hModule);
		g_hModule = hModule;
		break;
	case DLL_PROCESS_DETACH:
		// Process exit: the OS reclaims everything; touching D3D or MinHook
		// from under loader lock is what used to make DWM hang on logoff.
		// Explicit uninject already ran DwmLutShutdown before FreeLibrary.
		if (lpReserved == NULL)
		{
			ShutdownHooks(false);
		}
		break;
	default:
		break;
	}
	return TRUE;
}
