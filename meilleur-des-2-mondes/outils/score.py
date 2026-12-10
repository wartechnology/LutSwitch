import sys,numpy as np
from chc import triplets
Msrgb=np.array([[0.4124564,0.3575761,0.1804375],[0.2126729,0.7151522,0.0721750],[0.0193339,0.1191920,0.9503041]])
Wd65=Msrgb@np.ones(3)
def lab(X,W):
    f=lambda t: np.where(t>(6/29)**3,np.cbrt(np.maximum(t,0)),t/(3*(6/29)**2)+4/29)
    fx,fy,fz=[f(X[...,i]/W[i]) for i in range(3)]; return np.stack([116*fy-16,500*(fx-fy),200*(fy-fz)],-1)
def de00(l1,l2):
    L1,a1,b1=l1.T;L2,a2,b2=l2.T
    C1=np.hypot(a1,b1);C2=np.hypot(a2,b2);Cm=(C1+C2)/2;G=0.5*(1-np.sqrt(Cm**7/(Cm**7+25**7)))
    a1p=(1+G)*a1;a2p=(1+G)*a2;C1p=np.hypot(a1p,b1);C2p=np.hypot(a2p,b2)
    h1=np.degrees(np.arctan2(b1,a1p))%360;h2=np.degrees(np.arctan2(b2,a2p))%360
    dL=L2-L1;dC=C2p-C1p;dh=h2-h1;dh=np.where(dh>180,dh-360,np.where(dh<-180,dh+360,dh));dh=np.where(C1p*C2p==0,0,dh)
    dH=2*np.sqrt(C1p*C2p)*np.sin(np.radians(dh/2));Lm=(L1+L2)/2;Cmp=(C1p+C2p)/2
    hs=h1+h2;hm=np.where(np.abs(h1-h2)>180,(hs+360)/2,hs/2);hm=np.where(C1p*C2p==0,hs,hm)
    T=1-0.17*np.cos(np.radians(hm-30))+0.24*np.cos(np.radians(2*hm))+0.32*np.cos(np.radians(3*hm+6))-0.2*np.cos(np.radians(4*hm-63))
    SL=1+0.015*(Lm-50)**2/np.sqrt(20+(Lm-50)**2);SC=1+0.045*Cmp;SH=1+0.015*Cmp*T
    RT=-2*np.sqrt(Cmp**7/(Cmp**7+25**7))*np.sin(np.radians(60*np.exp(-((hm-275)/25)**2)))
    return np.sqrt((dL/SL)**2+(dC/SC)**2+(dH/SH)**2+RT*(dC/SC)*(dH/SH))
for p in sys.argv[1:]:
    t=triplets(p)
    gray=t[[7,10,13,16,19,22,25,28,31,34]]; Yw=gray[-1,1]; W=Wd65*Yw
    lv=np.arange(1,11)/10
    tg=np.outer(lv**2.4,Wd65)*Yw
    dg=de00(lab(tg,W),lab(gray,W))
    prim=t[[307,310,313,316,319,322]]
    cols=np.array([[1,0,0],[0,1,0],[0,0,1],[1,1,0],[0,1,1],[1,0,1]],float)
    tp=(Msrgb@cols.T).T*Yw
    dp=de00(lab(tp,W),lab(prim,W))
    xy=lambda X: X[:2]/X.sum()
    print(p.split('/')[-1]); print("  blanc Y=%.1f cd/m2 xy=(%.4f,%.4f)  [D65 0.3127,0.3290]"%(Yw,*xy(gray[-1])))
    print("  gris 10-100%%: dE moy %.2f max %.2f  "%(dg.mean(),dg.max()), np.round(dg,2))
    print("  prim/sec R G B Y C M: moy %.2f max %.2f "%(dp.mean(),dp.max()), np.round(dp,2))
