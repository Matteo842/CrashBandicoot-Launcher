import json,struct,sys,bisect
BASE=0x80010000
def L(p):
    d=open(p,'rb').read()[0x800:]; return d
U=L('us/SCUS_949.00'); E=L('eu/SCES_003.44')
M={int(a,16):int(b,16) for a,b in json.load(open('map.json'))['func'].items()}
keys=sorted(M)
def w(d,a): return struct.unpack_from('<I',d,a-BASE)[0]
for s in sys.argv[1:]:
    s=int(s,16); f=keys[bisect.bisect_right(keys,s)-1]; e=M[f]+(s-f)
    # search +-8 instrs for a jal in EU
    out=[]
    for dlt in range(-32,36,4):
        x=w(E,e+dlt)
        if x>>26==3: out.append((dlt,hex(0x80000000|((x&0x3ffffff)<<2))))
    print(hex(s),'in',hex(f),'->',hex(e),out)
