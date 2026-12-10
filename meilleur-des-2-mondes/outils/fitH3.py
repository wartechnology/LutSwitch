from resid import *
sys.path.insert(0,'/home/claude/chc'); from chc import triplets
from scipy.interpolate import PchipInterpolator
U="/mnt/user-data/uploads/"
idxg=[7,10,13,16,19,22,25,28,31,34]
ref=triplets(U+"b6922719-lg_rec_709_puissance_G24.chc")[idxg]          # LUT seule (sert d'etalon modele<->sonde)
m1=triplets(U+"57b16f74-test_sans_correction_residuel_avec_nosrgbvideoV2.chc")[idxg]
m2=triplets(U+"77eabfea-novideosrgb2.chc")[idxg]
meas=(m1+m2)/2
src='out/LG_base_optimisee_v2.nvbase'
raw=open(src).read().splitlines()
lines=[l.strip() for l in raw if l.strip() and not l.startswith('#')]
deg=np.array([[float(x) for x in l.split()] for l in lines[2:1026]]); Mx=np.array([[float(x) for x in l.split()] for l in lines[1027:1030]]); reg=np.array([[float(x) for x in l.split()] for l in lines[1031:2055]])
def hwB(c):
    idx=c*4+c//64; d=np.stack([deg[idx[:,k],k] for k in range(3)],1); lin=np.clip(d@Mx[:,:3].T,0,1)
    return np.stack([np.interp(lin[:,k]*1023,np.arange(1024),reg[:,k]) for k in range(3)],1)
lv=np.array([26,51,77,102,128,153,179,204,230,255]); c=np.repeat(lv[:,None],3,1)
Ld=Mo.tetra(L.transpose(2,1,0,3).copy(),c/255.); din=hwB(c)
FL=np.asarray(jF(jnp.array(Ld)))
Wd=np.array([0.95047,1.0,1.08883]); Yw=ref[-1,1]
ideal=np.outer((lv/255.)**2.4,Wd)*Yw
def Finv(target,x0):
    x=x0.copy()
    for it in range(30):
        f0=np.asarray(jF(jnp.array(x))); J=np.zeros((len(x),3,3)); h=1e-5
        for k in range(3):
            xp=x.copy(); xp[:,k]+=h; J[:,:,k]=(np.asarray(jF(jnp.array(xp)))-f0)/h
        JT=np.transpose(J,(0,2,1)); dx=np.linalg.solve(JT@J+1e-9*np.eye(3),(JT@(target-f0)[...,None]))[...,0]; x=np.clip(x+dx,1e-5,1.2)
    return x
deff=Finv(FL*meas/ref,din); dstar=Finv(FL*ideal/ref,din)
R=dstar/deff
R[-1]=np.array([1.0,0.99310562,0.99456487])   # blanc : calcule avec les primaires natives (vert -0,7 %, bleu -0,55 %)
DAMP=0.7; R=1+DAMP*(R-1)
for i in range(10): print(lv[i], 'din',np.round(din[i],4),'ratio',np.round(R[i],4))
new=np.empty_like(reg)
for k in range(3):
    xs=np.concatenate([[0.0],din[:,k]]); rs=np.concatenate([[R[0,k]],R[:,k]])
    o=np.argsort(xs); xs,rs=xs[o],rs[o]; keep=np.concatenate([[True],np.diff(xs)>1e-6]); xs,rs=xs[keep],rs[keep]
    f=PchipInterpolator(xs,rs,extrapolate=True)
    new[:,k]=np.clip(reg[:,k]*f(reg[:,k]),0,1)
    new[:,k]=np.maximum.accumulate(new[:,k])
print('max chg',np.abs(new-reg).max(), 'white',new[-1])
out=[]; hdr=[i for i,l in enumerate(raw) if l.strip()=="REGAMMA"][0]
out=raw[:hdr+1]+["%.8f %.8f %.8f"%tuple(v) for v in new]
out[1]="# v3 : v2 + correction en boucle fermee des gris (2 mesures HCFR de la v2 seule, amortie 70 %)"
open('out/LG_base_optimisee_v3.nvbase','w',newline="\r\n").write("\n".join(out)+"\n")
# prediction : erreur attendue apres correction (modele local)
print('ecrit v3')