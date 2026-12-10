import struct,sys,numpy as np
def triplets(p):
    b=open(p,'rb').read(); out=[]; i=0
    while True:
        j=b.find(b'taMCCxir',i)
        if j<0: break
        x=struct.unpack('<3d',b[j-24:j]); out.append(x); i=j+8
    return np.array(out)
if __name__=="__main__":
    for p in sys.argv[1:]:
        t=triplets(p); print(p,len(t))
        for k,v in enumerate(t):
            if np.all(np.abs(v)<1e3) and np.any(np.abs(v)>1e-6): print(k,np.round(v,3))
