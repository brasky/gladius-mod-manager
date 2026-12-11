import struct,sys
def walk(b):
    off=0; out=[]
    while off+16<=len(b):
        tag,size,a,c=struct.unpack_from('<4sIII',b,off)
        if not tag.isalnum() or size<16 or off+size>len(b)+16: break
        out.append((tag.decode(),size,a,c)); off+=size
    return out
for f in sys.argv[1:]:
    b=open(f,'rb').read()
    ch=walk(b)
    print(f,len(b),[(t,s,a,c) for t,s,a,c in ch][:24])
