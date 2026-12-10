"""Exporte une base optimisée : .nvbase (novideo_srgb valentin-base) + résiduel .cube (colordwm)."""
from resid import *
import sys
th=np.load(sys.argv[1]); outdir=sys.argv[2]; name=sys.argv[3]
dv,M,o,rv=np_params(th)
def dcurve(k,x): return np.interp(x,KD,dv[k])
# degamma : même échantillonnage que novideo_srgb (optimisation 8 bits)
deg=np.zeros((1024,3)); nextIndex=-1
for i in range(1,1024):
    index=i/1023; curr=i*255%1023; nxt=(i+1)*255%1023
    if nextIndex!=-1: index=nextIndex; nextIndex=-1
    elif nxt<curr:
        nextIndex=((i+1)*255//1023)/255
        if nxt!=0: index=nextIndex
    for k in range(3): deg[i,k]=dcurve(k,index)
reg=np.stack([np.interp(np.arange(1024)/1023,KR,rv[k]) for k in range(3)],1)
with open(f"{outdir}/{name}.nvbase","w",newline="\r\n") as f:
    f.write("NVBASE 1\n# base GPU optimisee contre LG_Rec709_Puissance_g24_v1.cube (profil ULTRAGEAR+ #1 2026-11-24)\n")
    f.write("DEGAMMA\n"); [f.write("%.8f %.8f %.8f\n"%tuple(r)) for r in deg]
    f.write("MATRIX\n"); [f.write("%.8f %.8f %.8f %.8f\n"%(M[i,0],M[i,1],M[i,2],o[i])) for i in range(3)]
    f.write("REGAMMA\n"); [f.write("%.8f %.8f %.8f\n"%tuple(r)) for r in reg]
z=residual(th,Lf)
with open(f"{outdir}/{name}_residuel.cube","w",newline="\n") as f:
    f.write('TITLE "%s residuel"\n# a utiliser dans colordwm AVEC %s.nvbase actif dans novideo_srgb\nLUT_3D_SIZE %d\n'%(name,name,n))
    for v in z: f.write("%.6f %.6f %.6f\n"%tuple(v))
print("ecrit",name)
