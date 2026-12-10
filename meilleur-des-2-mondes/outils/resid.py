from opt import *
def np_params(th):
    dv,M,o,rv=unpack(jnp.array(th)); return np.asarray(dv),np.asarray(M),np.asarray(o),np.asarray(rv)
def residual(th, Lv, iters=400):
    dv,M,o,rv=np_params(th)
    lo=rv[:,0]; hi=rv[:,-1]
    u=np.stack([np.interp(Lv[:,k],rv[k],KR) for k in range(3)],1)
    zero=Lv<=lo[None,:]+1e-7; one=Lv>=hi[None,:]-1e-7
    Mi=np.linalg.inv(M)
    dp=np.clip((u-o)@Mi.T,0,1)
    lr=0.5/np.linalg.norm(M,2)**2
    for _ in range(iters):
        lin=dp@M.T+o
        e=lin-u
        e=np.where(zero,np.maximum(lin,0),e); e=np.where(one,np.minimum(lin-1,0),e)
        dp=np.clip(dp-lr*2*(e@M),0,1)
    # degamma inverse -> code contenu z
    z=np.stack([np.interp(dp[:,k],dv[k],KD) for k in range(3)],1)
    return z
def B_np(th,z):
    out,_=base(jnp.array(th),jnp.array(z)); return np.asarray(out)
def evaluate(th,tag):
    T=jlab(jF(jnp.array(Lf)))
    dg=np.asarray(de00(T,jlab(jF(jnp.array(B_np(th,Gf))))))
    z=residual(th,Lf)
    dd=np.asarray(de00(T,jlab(jF(jnp.array(B_np(th,z))))))
    print("%s\n  JEU    (base seule)    : dE00 moy %.3f p95 %.3f p99 %.3f max %.3f"%(tag,dg.mean(),*np.percentile(dg,[95,99]),dg.max()))
    print("  BUREAU (base+residuel) : dE00 moy %.4f p95 %.4f p99 %.4f max %.3f  (>0.5: %.2f%%)"%(dd.mean(),*np.percentile(dd,[95,99]),dd.max(),100*(dd>0.5).mean()),flush=True)
    return z,dg,dd
if __name__=="__main__":
    import sys
    for f in sys.argv[1:]:
        th=np.load(f) if f!="init" else th0
        evaluate(th,f)
