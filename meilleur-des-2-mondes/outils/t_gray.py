from resid import *
import sys
th=np.load(sys.argv[1]); lam=float(sys.argv[2]); out=sys.argv[3]; iters=int(sys.argv[4]) if len(sys.argv)>4 else 1500
S=np.ones_like(th); S[72:81]=0.01; S[81:84]=0.0005
if os.environ.get("FREEZE_O"): th=th.copy(); th[81:84]=0; S[81:84]=0
f=make_loss(lam,0.5)
def fy(y):
    v,g=f(jnp.array(th+S*y)); return float(v), np.asarray(g)*S
res=minimize(fy, np.zeros_like(th), jac=True, method='L-BFGS-B', options=dict(maxiter=iters,maxcor=30))
print(res.message,res.nit,res.fun)
x=th+S*res.x; np.save(out,x); evaluate(x,out)
