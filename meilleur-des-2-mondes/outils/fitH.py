from resid import *
sys.path.insert(0,'/home/claude/chc'); from chc import triplets
U="/mnt/user-data/uploads/"
idxg=[7,10,13,16,19,22,25,28,31,34]
ref=triplets(U+"b6922719-lg_rec_709_puissance_G24.chc")[idxg]
chain=triplets(U+"57e53fdc-test_avec_correction_residuel_avec_nosrgbvideo.chc")[idxg]
basem=triplets(U+"a62a64fd-test_sans_correction_residuel_avec_nosrgbvideo.chc")[idxg]
lines=[l.strip() for l in open('out/LG_base_optimisee.nvbase') if l.strip() and not l.startswith('#')]
deg=np.array([[float(x) for x in l.split()] for l in lines[2:1026]]); Mx=np.array([[float(x) for x in l.split()] for l in lines[1027:1030]]); reg=np.array([[float(x) for x in l.split()] for l in lines[1031:2055]])
def hwB(c):
    idx=c*4+c//64; d=np.stack([deg[idx[:,k],k] for k in range(3)],1); lin=np.clip(d@Mx[:,:3].T,0,1)
    return np.stack([np.interp(lin[:,k]*1023,np.arange(1024),reg[:,k]) for k in range(3)],1)
lv=np.array([26,51,77,102,128,153,179,204,230,255]); c=np.repeat(lv[:,None],3,1)
Ld=Mo.tetra(L.transpose(2,1,0,3).copy(),c/255.); Bd=hwB(c)
FL=np.asarray(jF(jnp.array(Ld)))
def Finv(target,x0):
    x=x0.copy()
    for it in range(30):
        f0=np.asarray(jF(jnp.array(x))); J=np.zeros((len(x),3,3)); h=1e-5
        for k in range(3):
            xp=x.copy(); xp[:,k]+=h; J[:,:,k]=(np.asarray(jF(jnp.array(xp)))-f0)/h
        dx=np.linalg.solve(J,(target-f0)[...,None])[...,0]; x=np.clip(x+dx,1e-5,1.2)
    return x
ptsx=[];ptsy=[]
for meas,din,name in [(chain,Ld,"chaine"),(basem,Bd,"base")]:
    tgt=FL*(meas/ref)
    deff=Finv(tgt,din)
    print(name); 
    for i in range(10): print("  d=%s  -> eff %s  ratio %s"%(np.round(din[i],4),np.round(deff[i],4),np.round(deff[i]/din[i],4)))
    ptsx.append(din); ptsy.append(deff)
np.save("Hpts.npy",np.stack([np.concatenate(ptsx),np.concatenate(ptsy)]))
