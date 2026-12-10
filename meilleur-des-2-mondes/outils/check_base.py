from resid import *
import sys
th=np.load(sys.argv[1]) if sys.argv[1]!="init" else th0
T=jlab(jF(jnp.array(Lf)))
def game_de(zs):
    Lz=np.stack([Mo.tetra(L.transpose(2,1,0,3).copy(),zs[i:i+1])[0] for i in range(len(zs))])
    return np.asarray(de00(jlab(jF(jnp.array(Lz))),jlab(jF(jnp.array(B_np(th,zs))))))
g=np.linspace(0,1,21); gray=np.stack([g,g,g],1)
dg=game_de(gray); print("gris  : moy %.2f max %.2f"%(dg.mean(),dg.max()), np.round(dg,2))
cols=[];names=[]
for lvl in [1.0,0.75,0.5]:
    for nm,c in [("R",(1,0,0)),("G",(0,1,0)),("B",(0,0,1)),("C",(0,1,1)),("M",(1,0,1)),("Y",(1,1,0))]:
        cols.append(np.array(c)*lvl); names.append("%s%d"%(nm,lvl*100))
dc=game_de(np.array(cols,float)); print("prim/sec 100/75/50: moy %.2f max %.2f"%(dc.mean(),dc.max())); print(" ".join("%s:%.2f"%(n,v) for n,v in zip(names,dc)))
dgall=np.asarray(de00(T,jlab(jF(jnp.array(B_np(th,Gf))))))
i=np.argsort(-dgall)[:8]
for k in i: print(" pire jeu",Gf[k].round(3),"dE %.2f"%dgall[k])
Tn=np.asarray(T); C=np.hypot(Tn[:,1],Tn[:,2])
for lo,hi in [(0,5),(5,15),(15,40),(40,200)]:
    m=(C>=lo)&(C<hi); print(" chroma %3d-%3d : %5.1f%% du cube, dE00 jeu moy %.2f p95 %.2f"%(lo,hi,100*m.mean(),dgall[m].mean(),np.percentile(dgall[m],95)))
