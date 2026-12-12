import struct
class PE:
    def __init__(self,path):
        self.raw=open(path,'rb').read(); d=self.raw
        pe=struct.unpack_from('<I',d,0x3c)[0]
        self.machine=struct.unpack_from('<H',d,pe+4)[0]
        nsec=struct.unpack_from('<H',d,pe+6)[0]
        opt=pe+24; self.magic=struct.unpack_from('<H',d,opt)[0]
        self.imagebase=struct.unpack_from('<Q',d,opt+24)[0] if self.magic==0x20b else struct.unpack_from('<I',d,opt+28)[0]
        optsize=struct.unpack_from('<H',d,pe+20)[0]
        sh=opt+optsize; self.secs=[]
        for i in range(nsec):
            o=sh+i*40; name=d[o:o+8].rstrip(b'\0').decode('latin1')
            vsize,va,rsize,raw=struct.unpack_from('<IIII',d,o+8)
            self.secs.append((name,va,vsize,raw,rsize))
    def off2rva(self,off):
        for n,va,vs,raw,rs in self.secs:
            if raw<=off<raw+rs: return va+(off-raw)
        return None
    def rva2off(self,rva):
        for n,va,vs,raw,rs in self.secs:
            if va<=rva<va+vs and (rva-va)<rs: return raw+(rva-va)
        return None
    def va2off(self,va): return self.rva2off(va-self.imagebase)
    def off2va(self,off):
        r=self.off2rva(off); return self.imagebase+r if r is not None else None
    def finds(self,pat,limit=50):
        out=[];i=0
        while True:
            i=self.raw.find(pat,i)
            if i<0 or len(out)>=limit: break
            out.append(i); i+=1
        return out
