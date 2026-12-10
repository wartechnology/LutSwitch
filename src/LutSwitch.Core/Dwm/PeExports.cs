using System.Text;

namespace LutSwitch.Core.Dwm;

/// <summary>Lecture de la table d'exports d'une DLL PE (fichier local ou mémoire d'un autre process).</summary>
public static class PeExports
{
    /// <summary>Lecteur d'octets à une adresse virtuelle relative (RVA) ; renvoie faux si illisible.</summary>
    public delegate bool RvaReader(long rva, byte[] buffer);

    /// <summary>Noms exportés et leur RVA.</summary>
    public static Dictionary<string, uint> Read(RvaReader read)
    {
        var result = new Dictionary<string, uint>(StringComparer.Ordinal);
        var dos = new byte[0x40];
        if (!read(0, dos) || dos[0] != 'M' || dos[1] != 'Z') return result;
        int nt = BitConverter.ToInt32(dos, 0x3C);
        var hdr = new byte[0x40];
        if (!read(nt, hdr) || hdr[0] != 'P' || hdr[1] != 'E') return result;
        ushort magic = BitConverter.ToUInt16(hdr, 0x18);
        int dataDir = magic == 0x20B ? 0x70 : 0x60;
        var entry = new byte[8];
        if (!read(nt + 0x18 + dataDir, entry)) return result;
        uint expRva = BitConverter.ToUInt32(entry, 0), expSize = BitConverter.ToUInt32(entry, 4);
        if (expRva == 0 || expSize == 0) return result;
        var dir = new byte[40];
        if (!read(expRva, dir)) return result;
        uint count = BitConverter.ToUInt32(dir, 24), funcs = BitConverter.ToUInt32(dir, 28),
             names = BitConverter.ToUInt32(dir, 32), ords = BitConverter.ToUInt32(dir, 36);
        var b4 = new byte[4];
        var b2 = new byte[2];
        for (uint i = 0; i < Math.Min(count, 4096u); i++)
        {
            if (!read(names + i * 4, b4)) break;
            uint nameRva = BitConverter.ToUInt32(b4, 0);
            var nb = new byte[64];
            if (!read(nameRva, nb)) continue;
            int len = Array.IndexOf(nb, (byte)0);
            if (len <= 0) continue;
            if (!read(ords + i * 2, b2)) break;
            if (!read(funcs + BitConverter.ToUInt16(b2, 0) * 4u, b4)) break;
            result[Encoding.ASCII.GetString(nb, 0, len)] = BitConverter.ToUInt32(b4, 0);
        }
        return result;
    }

    /// <summary>Exports d'un fichier DLL sur disque (conversion RVA → offset fichier par les sections).</summary>
    public static Dictionary<string, uint> ReadFile(string path)
    {
        var data = File.ReadAllBytes(path);
        int nt = BitConverter.ToInt32(data, 0x3C);
        int sections = BitConverter.ToUInt16(data, nt + 6);
        int optSize = BitConverter.ToUInt16(data, nt + 20);
        int sec0 = nt + 24 + optSize;
        long ToOffset(long rva)
        {
            if (rva < BitConverter.ToUInt32(data, nt + 24 + 60)) return rva; // en-têtes (SizeOfHeaders)
            for (int s = 0; s < sections; s++)
            {
                int o = sec0 + s * 40;
                uint va = BitConverter.ToUInt32(data, o + 12), vsize = BitConverter.ToUInt32(data, o + 8), raw = BitConverter.ToUInt32(data, o + 20);
                if (rva >= va && rva < va + Math.Max(vsize, BitConverter.ToUInt32(data, o + 16))) return rva - va + raw;
            }
            return -1;
        }
        return Read((rva, buf) =>
        {
            long off = ToOffset(rva);
            if (off < 0 || off >= data.Length) return false;
            int n = (int)Math.Min(buf.Length, data.Length - off);
            Array.Clear(buf);
            Array.Copy(data, off, buf, 0, n);
            return true;
        });
    }
}
