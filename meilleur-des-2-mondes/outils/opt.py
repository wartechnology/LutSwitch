import sys, json, numpy as np, jax, jax.numpy as jnp
jax.config.update("jax_enable_x64", True)
from scipy.optimize import minimize
import model as Mo
sys.path.insert(0,__import__('os').path.dirname(__file__)); import rl

# ---------- données
L,n=Mo.read_cube(Mo.CUBE)                       # [b][g][r]
r=np.linspace(0,1,n); grid=np.stack(np.meshgrid(r,r,r,indexing='ij'),-1)[...,::-1]
Lf=L.reshape(-1,3); Gf=grid.reshape(-1,3)
import os
step=int(os.environ.get("STEP","4"))
idx=np.array([(b*n+g)*n+rr for b in range(0,n,step) for g in range(0,n,step) for rr in range(0,n,step)])
X=Gf[idx]; LT=Lf[idx]
INP=jnp.array(np.stack(Mo.INP)); CLUT=jnp.array(Mo.CLUT); OUTC=jnp.array(np.stack(Mo.OUTC))
def jinterp_tab(tab,x): return jnp.interp(jnp.clip(x,0,1),jnp.linspace(0,1,tab.shape[0]),tab)
def jtetra(lut,rgb):
    m=lut.shape[0]; x=jnp.clip(rgb,0,1)*(m-1); i=jnp.minimum(jnp.floor(x).astype(int),m-2); f=x-i
    o=jnp.argsort(-f,axis=1); fs=-jnp.sort(-f,axis=1)
    e=jnp.eye(3,dtype=int); acc=jnp.zeros_like(i); res=lut[i[:,0],i[:,1],i[:,2]]*(1-fs[:,0:1])
    for k in range(3):
        acc=acc+e[o[:,k]]; j=i+acc; cur=lut[j[:,0],j[:,1],j[:,2]]
        w=(fs[:,k]-(fs[:,k+1] if k<2 else 0.))[:,None]; res=res+cur*w
    return res
def jF(d):  # vcgt = identité
    x=jnp.stack([jinterp_tab(INP[k],d[:,k]) for k in range(3)],1); y=jtetra(CLUT,x)
    return jnp.stack([jinterp_tab(OUTC[k],y[:,k]) for k in range(3)],1)
W=np.asarray(jF(jnp.ones((1,3))))[0]
def jlab(Xyz):
    x=Xyz/W; f=lambda t: jnp.where(t>216/24389,jnp.cbrt(jnp.maximum(t,1e-12)),(24389/27*t+16)/116)
    fx,fy,fz=f(x[:,0]),f(x[:,1]),f(x[:,2]); return jnp.stack([116*fy-16,500*(fx-fy),200*(fy-fz)],1)
def de00(a,b):
    L1,a1,b1=a.T;L2,a2,b2=b.T; eps=1e-9
    C1=jnp.sqrt(a1**2+b1**2+eps);C2=jnp.sqrt(a2**2+b2**2+eps);Cb=(C1+C2)/2;G=0.5*(1-jnp.sqrt(Cb**7/(Cb**7+25.**7)))
    a1p=(1+G)*a1;a2p=(1+G)*a2;C1p=jnp.sqrt(a1p**2+b1**2+eps);C2p=jnp.sqrt(a2p**2+b2**2+eps)
    h1=jnp.degrees(jnp.arctan2(b1,a1p+eps))%360;h2=jnp.degrees(jnp.arctan2(b2,a2p+eps))%360
    dL=L2-L1;dC=C2p-C1p;dh=h2-h1;dh=jnp.where(dh>180,dh-360,jnp.where(dh<-180,dh+360,dh))
    dH=2*jnp.sqrt(C1p*C2p)*jnp.sin(jnp.radians(dh/2));Lb=(L1+L2)/2;Cbp=(C1p+C2p)/2
    hs=h1+h2;hb=jnp.where(jnp.abs(h1-h2)>180,jnp.where(hs<360,(hs+360)/2,(hs-360)/2),hs/2)
    T=1-0.17*jnp.cos(jnp.radians(hb-30))+0.24*jnp.cos(jnp.radians(2*hb))+0.32*jnp.cos(jnp.radians(3*hb+6))-0.2*jnp.cos(jnp.radians(4*hb-63))
    SL=1+0.015*(Lb-50)**2/jnp.sqrt(20+(Lb-50)**2);SC=1+0.045*Cbp;SH=1+0.015*Cbp*T
    RT=-jnp.sin(jnp.radians(2*30*jnp.exp(-((hb-275)/25)**2)))*2*jnp.sqrt(Cbp**7/(Cbp**7+25.**7))
    return jnp.sqrt((dL/SL)**2+(dC/SC)**2+(dH/SH)**2+RT*(dC/SC)*(dH/SH)+eps)
TLAB=jlab(jF(jnp.array(LT)))

# ---------- paramétrage de la base matérielle
KD=np.linspace(0,1,25)                                   # noeuds degamma (entrée contenu)
KR=np.array([0,1,2,3,4,5,6,8,10,12,16,20,24,32,40,48,64,80,96,128,160,192,256,320,384,448,512,640,768,896,1023])/1023.
sp=jax.nn.softplus
def spinv(y): y=np.maximum(y,1e-7); return np.log(np.expm1(y))
def curve_vals(p, lo, hi):
    inc=sp(p); c=jnp.concatenate([jnp.zeros(1),jnp.cumsum(inc)]); return lo+(hi-lo)*c/c[-1]
def unpack(th):
    i=0
    dp=th[i:i+3*24].reshape(3,24); i+=72
    M=th[i:i+9].reshape(3,3); i+=9
    o=th[i:i+3]; i+=3
    rp=th[i:i+3*30].reshape(3,30); i+=90
    rlo=jax.nn.sigmoid(th[i:i+3]); i+=3
    rhi=jax.nn.sigmoid(th[i:i+3]); i+=3
    dv=jnp.stack([curve_vals(dp[k],0.,1.) for k in range(3)])
    rv=jnp.stack([curve_vals(rp[k],rlo[k]*0.05,1-0.05*(1-rhi[k])*0+ (rhi[k]-1)*0.05) for k in range(3)])
    return dv,M,o,rv
def base(th,z):
    dv,M,o,rv=unpack(th)
    d=jnp.stack([jnp.interp(z[:,k],KD,dv[k]) for k in range(3)],1)
    lin=d@M.T+o
    c=jnp.clip(lin,0,1)
    return jnp.stack([jnp.interp(c[:,k],KR,rv[k]) for k in range(3)],1), lin
def reach(th,Lv):
    dv,M,o,rv=unpack(th)
    v=jnp.stack([jnp.interp(Lv[:,k],rv[k],KR) for k in range(3)],1)
    below=jnp.maximum(rv[:,0][None,:]-Lv,0)                  # demandé sous le min de regamma
    d=(v-o)@jnp.linalg.inv(M).T
    # relaxation : canal à 0 (ou 1) en sortie peut venir d'un lin <=0 (>=1) -> on ne pénalise pas ces cas pour d, approx
    return jnp.maximum(-d,0),jnp.maximum(d-1,0),below

# ---------- init = base novideo_srgb
Mprof,trcs,vc,_=rl.load_icc(Mo.ICC)
M0=np.linalg.inv(Mprof)@rl.rgb_to_pcs(rl.TARGETS['srgb'])
d0=KD**2.4
r0v=np.stack([trcs[k].inverse(KR) for k in range(3)])
th0=[]
for k in range(3): th0+=list(spinv(np.diff(d0)))
th0+=list(M0.ravel())+[0,0,0]
for k in range(3): th0+=list(spinv(np.diff(r0v[k])/(r0v[k,-1]-r0v[k,0]+1e-9)))
th0+=[-6,-6,-6]+[6,6,6]
th0=np.array(th0,float)
LALL=jnp.array(Lf)
CHR=jnp.sqrt(TLAB[:,1]**2+TLAB[:,2]**2)
WN=1+4*jnp.exp(-CHR/8)
WN=WN/WN.mean()
GZ=np.linspace(0,1,128); GZ3=np.stack([GZ,GZ,GZ],1)
GL=np.stack([Mo.tetra(L.transpose(2,1,0,3).copy(),GZ3[i:i+1])[0] for i in range(len(GZ3))])
GLAB=jlab(jF(jnp.array(GL)))
WG=float(os.environ.get("WG","3"))
def de94(T,P):
    C1=jnp.sqrt(T[:,1]**2+T[:,2]**2); C2=jnp.sqrt(P[:,1]**2+P[:,2]**2+1e-6)
    SC=1+0.045*C1; SH=1+0.015*C1
    dL=P[:,0]-T[:,0]; da=P[:,1]-T[:,1]; db=P[:,2]-T[:,2]; dC=C2-C1
    e2=dL**2+dC**2/SC**2+jnp.maximum(da**2+db**2-dC**2,0)/SH**2
    return jnp.sqrt(e2+1e-8)
def smax(x,k=8.): return jnp.log(jnp.mean(jnp.exp(k*x)))/k
def make_loss(lam, wmax):
    def loss(th):
        out,_=base(th,jnp.array(X)); P=jlab(jF(out)); d=de94(TLAB,P)
        og,_=base(th,jnp.array(GZ3)); dgr=de94(GLAB,jlab(jF(og)))
        a,b,c=reach(th,LALL)
        pen=jnp.mean(a**2+b**2+c**2)*1e4
        return jnp.mean(WN*d)+wmax*jnp.sqrt(jnp.mean(WN*d**2))+WG*(jnp.mean(dgr)+0.3*smax(dgr))+lam*pen
    return jax.jit(jax.value_and_grad(loss))
def run(lam,wmax,th,iters=400):
    f=make_loss(lam,wmax)
    res=minimize(lambda t: tuple(np.asarray(v) for v in f(jnp.array(t))), th, jac=True, method='L-BFGS-B', options=dict(maxiter=iters))
    return res.x,res.fun
def report(th,tag):
    out,_=base(th,jnp.array(Gf)); P=jlab(jF(out)); T=jlab(jF(jnp.array(Lf))); d=np.asarray(de00(T,P))
    a,b,c=reach(th,LALL); v=np.asarray(jnp.maximum(jnp.maximum(a,b),c).max(1))
    print("%s | JEU dE00 moy %.3f p95 %.3f p99 %.3f max %.3f | noeuds inatteignables %.2f%% (viol max %.4f)"%(tag,d.mean(),np.percentile(d,95),np.percentile(d,99),d.max(),100*(v>1e-4).mean(),v.max()),flush=True)
    return d
if __name__=="__main__":
    report(th0,"init novideo")
    th=th0
    for lam,wmax,tag in [(0.0,0.5,"libre"),]:
        th,fv=run(lam,wmax,th,300); report(th,tag)
    np.save("th_free.npy",th)
