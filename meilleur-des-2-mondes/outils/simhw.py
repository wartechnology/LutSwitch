"""Simulation matérielle à partir des fichiers exportés (.nvbase + résiduel .cube)."""
from opt import *
import sys
nv=sys.argv[1]; cube=sys.argv[2]
lines=[l.strip() for l in open(nv) if l.strip() and not l.startswith('#')]
deg=np.array([[float(x) for x in l.split()] for l in lines[2:1026]])
Mx=np.array([[float(x) for x in l.split()] for l in lines[1027:1030]])
reg=np.array([[float(x) for x in l.split()] for l in lines[1031:2055]])
def hw(codes):  # codes 8 bits entiers
    idx=codes*4+codes//64
    d=np.stack([deg[idx[:,k],k] for k in range(3)],1)
    lin=np.clip(d@Mx[:,:3].T+Mx[:,3],0,1)
    return np.stack([np.interp(lin[:,k],np.arange(1024)/1023,reg[:,k]) for k in range(3)],1)
R,_=Mo.read_cube(cube)
rng=np.random.default_rng(1); c=rng.integers(0,256,(60000,3)); c=np.vstack([c,np.repeat(np.arange(256)[:,None],3,1)])
z=c/255.
Lz=Mo.tetra(L.transpose(2,1,0,3).copy(),z); T=jlab(jF(jnp.array(Lz)))
game=hw(c)
Rz=Mo.tetra(R.transpose(2,1,0,3).copy(),z)
# DWM sort en 8 bits avec dither : on moyenne les deux codes voisins pondérés
lo=np.floor(Rz*255).astype(int); fr=Rz*255-lo; hi=np.minimum(lo+1,255)
Xd=0
for m in range(8):
    bits=[(m>>k)&1 for k in range(3)]
    code=np.stack([hi[:,k] if bits[k] else lo[:,k] for k in range(3)],1)
    w=np.prod(np.stack([fr[:,k] if bits[k] else 1-fr[:,k] for k in range(3)],1),1)[:,None]
    Xd=Xd+w*np.asarray(jF(jnp.array(hw(code))))   # mélange optique du dither
dg=np.asarray(de00(T,jlab(jF(jnp.array(game))))); dd=np.asarray(de00(T,jlab(jnp.array(Xd))))
g=dg[-256:]
print("SIMU MATERIELLE  jeu : moy %.3f p95 %.3f max %.3f | gris moy %.3f max %.3f"%(dg.mean(),np.percentile(dg,95),dg.max(),g.mean(),g.max()))
print("                 bureau : moy %.3f p95 %.3f p99 %.3f max %.3f"%(dd.mean(),np.percentile(dd,95),np.percentile(dd,99),dd.max()))
