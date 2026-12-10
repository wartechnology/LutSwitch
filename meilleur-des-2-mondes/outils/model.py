import os, struct, numpy as np
ROOT=os.path.join(os.path.dirname(os.path.abspath(__file__)),"..","..","inputs")
ICC=os.path.join(ROOT,r"ULTRAGEAR+ #1 2026-11-24 19-04 S XYZLUT+MTX.icm")
CUBE=os.path.join(ROOT,"LG_Rec709_Puissance_g24_v1.cube")
def load():
    b=open(ICC,'rb').read(); n=struct.unpack(">I",b[0x80:0x84])[0]; T={}
    for i in range(n):
        sig,off,size=struct.unpack(">4sII",b[0x84+12*i:0x84+12*i+12]); T[sig.decode('latin-1')]=(off,size)
    off,_=T['A2B1']; pts=b[off+10]; o=off+12+36; nie,noe=struct.unpack(">HH",b[o:o+4]); o+=4
    inp=[];outc=[]
    for _ in range(3): inp.append(np.array(struct.unpack(">%dH"%nie,b[o:o+2*nie]))/65535.); o+=2*nie
    clut=np.array(struct.unpack(">%dH"%(pts**3*3),b[o:o+2*pts**3*3]),float).reshape(pts,pts,pts,3)/65535.; o+=2*pts**3*3
    for _ in range(3): outc.append(np.array(struct.unpack(">%dH"%noe,b[o:o+2*noe]))/32768.); o+=2*noe
    off,_=T['vcgt']; typ,=struct.unpack(">I",b[off+8:off+12]); nch,ne,es=struct.unpack(">HHH",b[off+12:off+18]); o=off+18; vc=[]
    for _ in range(nch):
        if es==2: vc.append(np.array(struct.unpack(">%dH"%ne,b[o:o+2*ne]))/65535.); o+=2*ne
        else: vc.append(np.frombuffer(b[o:o+ne],np.uint8)/255.); o+=ne
    wt=[struct.unpack(">i",b[T['wtpt'][0]+8+4*j:T['wtpt'][0]+12+4*j])[0]/65536 for j in range(3)]
    return inp,clut,outc,vc,np.array(wt)
INP,CLUT,OUTC,VC,WT=load()
def interp1(v,x): return np.interp(np.clip(x,0,1),np.linspace(0,1,len(v)),v)
def tetra(lut,rgb):
    n=lut.shape[0]; x=np.clip(rgb,0,1)*(n-1); i=np.minimum(np.floor(x).astype(int),n-2); f=x-i
    r,g,b=f[:,0],f[:,1],f[:,2]; i0,i1,i2=i[:,0],i[:,1],i[:,2]
    def c(a,bb,cc): return lut[i0+a,i1+bb,i2+cc]
    c000=c(0,0,0);c111=c(1,1,1)
    out=np.zeros_like(rgb)
    conds=[(r>=g)&(g>=b),(r>=b)&(b>g),(b>r)&(r>=g),(g>r)&(r>=b),(g>=b)&(b>r),(b>g)&(g>r)]
    # generic: sort
    o=np.argsort(-f,axis=1); fs=-np.sort(-f,axis=1)
    e=np.eye(3,dtype=int); acc=np.zeros((len(rgb),3),int); prev=c000; res=c000*(1-fs[:,0:1])
    for k in range(3):
        acc=acc+e[o[:,k]]; cur=lut[i0+acc[:,0],i1+acc[:,1],i2+acc[:,2]]
        w=(fs[:,k]-(fs[:,k+1] if k<2 else 0))[:,None]; res=res+cur*w
    return res
def F_pre(rgb):  # A2B1 : valeurs avant vcgt -> XYZ D50 relatif
    x=np.stack([interp1(INP[k],rgb[:,k]) for k in range(3)],1); y=tetra(CLUT,x)
    return np.stack([interp1(OUTC[k],y[:,k]) for k in range(3)],1)
def vcgt(x): return np.stack([interp1(VC[k],x[:,k]) for k in range(3)],1)
def vcgt_inv(y):
    out=np.empty_like(y)
    for k in range(3):
        v=np.maximum.accumulate(VC[k]); out[:,k]=np.interp(y[:,k],v,np.linspace(0,1,len(v)))
    return out
def F_drive(d): return F_pre(vcgt_inv(d))   # valeur réellement envoyée à l'écran -> XYZ
def read_cube(path):
    data=[];size=None
    for line in open(path,errors='replace'):
        s=line.strip()
        if not s or s[0]=='#': continue
        if s.upper().startswith('LUT_3D_SIZE'): size=int(s.split()[1]); continue
        if s[0].isdigit() or s[0] in '-.': data.append([float(v) for v in s.split()[:3]])
    return np.array(data).reshape(size,size,size,3),size
def lab(X,W):
    x=X/W; f=lambda t: np.where(t>216/24389,np.cbrt(np.maximum(t,0)),(24389/27*t+16)/116)
    fx,fy,fz=f(x[:,0]),f(x[:,1]),f(x[:,2]); return np.stack([116*fy-16,500*(fx-fy),200*(fy-fz)],1)
