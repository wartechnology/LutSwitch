import numpy as np, sys
sys.path.insert(0,'.')
import residual_lut as R
icc, cube, res, tgt = sys.argv[1:5]
Mprof,trcs,vcgt,_=R.load_icc(icc)
M=np.linalg.inv(Mprof)@R.rgb_to_pcs(R.TARGETS[tgt]); g=R.GammaCurve(2.4)
L,n=R.read_cube(cube); y=L.reshape(-1,3)
Rr,_=R.read_cube(res); z=Rr.reshape(-1,3)
def B(z):
    lin=(M@g.sample(z).T).T
    return np.stack([vcgt[j].sample(trcs[j].inverse(np.clip(lin[:,j],0,1))) for j in range(3)],1)
def disp(sig):
    u=np.stack([trcs[j].sample(vcgt[j].inverse(np.clip(sig[:,j],0,1))) for j in range(3)],1)
    return (Mprof@u.T).T
def lab(X):
    w=R.D50; f=lambda t: np.where(t>(6/29)**3, np.cbrt(np.maximum(t,0)), t/(3*(6/29)**2)+4/29)
    fx,fy,fz=[f(X[:,i]/w[i]) for i in range(3)]
    return np.stack([116*fy-16,500*(fx-fy),200*(fy-fz)],1)
def de(L1,L2):
    Lb1,a1,b1=L1.T; Lb2,a2,b2=L2.T
    C1=np.hypot(a1,b1); C2=np.hypot(a2,b2); Cm=(C1+C2)/2
    G=0.5*(1-np.sqrt(Cm**7/(Cm**7+25**7))); a1p=(1+G)*a1; a2p=(1+G)*a2
    C1p=np.hypot(a1p,b1); C2p=np.hypot(a2p,b2)
    h1=np.degrees(np.arctan2(b1,a1p))%360; h2=np.degrees(np.arctan2(b2,a2p))%360
    dL=Lb2-Lb1; dC=C2p-C1p; dh=h2-h1; dh=np.where(dh>180,dh-360,np.where(dh<-180,dh+360,dh)); dh=np.where(C1p*C2p==0,0,dh)
    dH=2*np.sqrt(C1p*C2p)*np.sin(np.radians(dh/2)); Lm=(Lb1+Lb2)/2; Cmp=(C1p+C2p)/2
    hs=h1+h2; hm=np.where(np.abs(h1-h2)>180,(hs+360)/2,hs/2); hm=np.where(C1p*C2p==0,hs,hm)
    T=1-0.17*np.cos(np.radians(hm-30))+0.24*np.cos(np.radians(2*hm))+0.32*np.cos(np.radians(3*hm+6))-0.20*np.cos(np.radians(4*hm-63))
    SL=1+0.015*(Lm-50)**2/np.sqrt(20+(Lm-50)**2); SC=1+0.045*Cmp; SH=1+0.015*Cmp*T
    RT=-2*np.sqrt(Cmp**7/(Cmp**7+25**7))*np.sin(np.radians(60*np.exp(-((hm-275)/25)**2)))
    return np.sqrt((dL/SL)**2+(dC/SC)**2+(dH/SH)**2+RT*(dC/SC)*(dH/SH))
r=np.linspace(0,1,n); grid=np.stack(np.meshgrid(r,r,r,indexing='ij'),-1)[...,::-1].reshape(-1,3)
ref=lab(disp(y))
for name,d in [('bureau base+residuel vs ta LUT',de(ref,lab(disp(B(z))))),('jeu base seule vs ta LUT',de(ref,lab(disp(B(grid)))))]:
    print(f"[{tgt}] {name}: moyen {d.mean():.2f} 95% {np.percentile(d,95):.2f} max {d.max():.2f}")
