import numpy as np
from scipy.interpolate import PchipInterpolator
P=np.load("Hpts.npy"); dx=P[0].reshape(2,10,3); dy=P[1].reshape(2,10,3)
src="out/LG_base_optimisee.nvbase"; dst="out/LG_base_optimisee_v2.nvbase"
raw=open(src).read().splitlines()
hdr=[i for i,l in enumerate(raw) if l.strip()=="REGAMMA"][0]
reg=np.array([[float(x) for x in raw[hdr+1+i].split()] for i in range(1024)])
new=np.empty_like(reg)
for k in range(3):
    d=dx[:,:,k].mean(0); r=(dy[:,:,k]/dx[:,:,k]).mean(0)
    xs=np.concatenate([[0.0],d,[1.0]]); rs=np.concatenate([[r[0]],r,[r[-1]]])
    o=np.argsort(xs); xs,rs=xs[o],rs[o]
    keep=np.concatenate([[True],np.diff(xs)>1e-6]); xs,rs=xs[keep],rs[keep]
    ratio=PchipInterpolator(xs,rs)
    grid=np.linspace(0,1.2,24001); H=grid*ratio(np.clip(grid,0,1))
    H=np.maximum.accumulate(H)
    new[:,k]=np.clip(np.interp(reg[:,k],H,grid),0,1)
    print("canal",k,"ratio pts",np.round(r,4)," reg[100..] old",np.round(reg[[5,20,100,500,1023],k],4),"new",np.round(new[[5,20,100,500,1023],k],4))
out=raw[:hdr+1]+["%.8f %.8f %.8f"%tuple(v) for v in new]
out[1]="# v2 : base optimisee + correction mesuree du chemin GPU (HCFR 2026-12-09, gris chaine/base vs LUT)"
open(dst,"w",newline="\r\n").write("\n".join(out)+"\n")
print("ecrit",dst,len(out))
