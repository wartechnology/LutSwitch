import numpy as np
src='out/LG_base_optimisee_v3.nvbase'; dst='out/LG_base_optimisee_v5.nvbase'
raw=open(src).read().splitlines()
lines=[l.strip() for l in raw if l.strip() and not l.startswith('#')]
deg=np.array([[float(x) for x in l.split()] for l in lines[2:1026]]); Mx=np.array([[float(x) for x in l.split()] for l in lines[1027:1030]]); reg=np.array([[float(x) for x in l.split()] for l in lines[1031:2055]])
def lin_of(c):
    c=np.atleast_2d(c); idx=c*4+c//64; d=np.stack([deg[idx[:,k],k] for k in range(3)],1); return np.clip(d@Mx[:,:3].T,0,1)
def out_of(lin,R): return np.stack([np.interp(lin[:,k]*1023,np.arange(1024),R[:,k]) for k in range(3)],1)
lw=lin_of(np.array([255,255,255]))[0]; l9=lin_of(np.array([230,230,230]))[0]
ow=out_of(lin_of(np.array([255,255,255])),reg)[0]
target=np.array([0.998249,0.992476*(1-0.0037),0.992653*(1-0.0066)])   # v5 : pente mesuree v3->v4 extrapolee
print('lin blanc',lw,'lin 90%',l9); print('sortie v3 blanc',ow,'-> cible',target)
x=np.arange(1024)/1023; new=reg.copy()
for k in range(3):
    r=target[k]/ow[k]
    t=np.clip((x-l9[k])/max(lw[k]-l9[k],1e-6),0,1); s=t*t*(3-2*t)
    new[:,k]=reg[:,k]*(1+(r-1)*s)
    new[:,k]=np.maximum.accumulate(np.clip(new[:,k],0,1))
print('verif blanc v4',out_of(lin_of(np.array([255,255,255])),new)[0])
print('verif 90% v3/v4',out_of(lin_of(np.array([230,230,230])),reg)[0],out_of(lin_of(np.array([230,230,230])),new)[0])
print('rouge pur v3/v4',out_of(lin_of(np.array([255,0,0])),reg)[0],out_of(lin_of(np.array([255,0,0])),new)[0])
hdr=[i for i,l in enumerate(raw) if l.strip()=="REGAMMA"][0]
out=raw[:hdr+1]+["%.8f %.8f %.8f"%tuple(v) for v in new]
out[1]="# v5 : v4 + correction du blanc extrapolee depuis la mesure v3->v4 (vert -0,37 %, bleu -0,66 % au sommet), raccord doux depuis 90 %"
open(dst,'w',newline="\r\n").write("\n".join(out)+"\n"); print('ecrit',dst)
