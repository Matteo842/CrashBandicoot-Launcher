import struct, sys, collections, json
BASE=0x80010000
def load(p):
    d=open(p,'rb').read(); t=d[0x800:]; return [struct.unpack_from('<I',t,i)[0] for i in range(0,len(t)-3,4)]
def funcs(w):
    tg=set()
    for x in w:
        if x>>26==3: tg.add(0x80000000|((x&0x3ffffff)<<2))
    tg=sorted(a for a in tg if BASE<=a<BASE+len(w)*4)
    return tg
def norm(x):
    op=x>>26
    if op==0: return x  # R-type full (no imm except shamt)
    if op in (2,3): return op<<26
    return x&0xffff0000  # I-type: keep op rs rt
def sig(w,a,b):
    return tuple(norm(x) for x in w[(a-BASE)//4:(b-BASE)//4])
U=load('us/SCUS_949.00'); E=load('eu/SCES_003.44')
fu=funcs(U); fe=funcs(E)
def table(w,f):
    out={}
    for i,a in enumerate(f):
        b=f[i+1] if i+1<len(f) else BASE+len(w)*4
        out[a]=sig(w,a,min(b,a+4*4096))
    return out
tu=table(U,fu); te=table(E,fe)
he=collections.defaultdict(list)
for a,s in te.items(): he[s].append(a)
hu=collections.defaultdict(list)
for a,s in tu.items(): hu[s].append(a)
m={}
for a,s in tu.items():
    if len(hu[s])==1 and len(he.get(s,[]))==1: m[a]=he[s][0]
amb=sum(1 for a,s in tu.items() if a not in m and s in he)
print('us funcs',len(fu),'eu funcs',len(fe),'unique match',len(m),'ambiguous',amb,'no match',len(fu)-len(m)-amb)
off=collections.Counter(m[a]-a for a in m)
print('top offsets',[(hex(o),c) for o,c in off.most_common(8)])
json.dump({hex(a):hex(b) for a,b in sorted(m.items())},open('fmap.json','w'),indent=0)
# order fill: between consecutive anchors, pair remaining funcs with same signature in order
anc=sorted(m.items())
for (ua,ea),(ub,eb) in zip([(BASE,BASE)]+anc, anc+[(BASE+len(U)*4,BASE+len(E)*4)]):
    us=[a for a in fu if ua<a<ub and a not in m]; es=[a for a in fe if ea<a<eb and a not in m.values()]
    j=0
    for a in us:
        for k in range(j,len(es)):
            if te[es[k]]==tu[a]: m[a]=es[k]; j=k+1; break
    us=[a for a in fu if ua<a<ub and a not in m]; es=[a for a in fe if ea<a<eb and a not in m.values()]
    if len(us)==len(es):
        for a,b in zip(us,es): m.setdefault(a,b)
print('after fill',len(m),'of',len(fu))
# data map via lui/addiu|lw|sw pairs at same index in same-size matched funcs
def hi_lo(w,a,n):
    out=[]; 
    i0=(a-BASE)//4
    lui={}
    for k in range(n):
        x=w[i0+k]; op=x>>26; rt=(x>>16)&31; rs=(x>>21)&31
        if op==15: lui[rt]=(x&0xffff)<<16; continue
        if op in (9,35,43,32,33,36,37,40,41,13,8) and rs in lui:
            imm=x&0xffff
            v=(lui[rs]|imm) if op==13 else (lui[rs]+(imm-0x10000 if imm&0x8000 else imm))&0xffffffff
            out.append((k,v))
    return dict(out)
dm=collections.defaultdict(collections.Counter)
for a,b in m.items():
    if len(tu[a])==len(te[b]) and tu[a]==te[b]:
        n=len(tu[a]); x=hi_lo(U,a,n); y=hi_lo(E,b,n)
        for k,v in x.items():
            if k in y and 0x80000000<=v<0x80200000: dm[v][y[k]]+=1
dmap={a:c.most_common(1)[0][0] for a,c in dm.items()}
print('data addrs mapped',len(dmap))
inst=[]
json.dump({'func':{hex(a):hex(b) for a,b in sorted(m.items())},'data':{hex(a):hex(b) for a,b in sorted(dmap.items())}},open('map.json','w'),indent=0)
# check runtime + config addresses
import re,glob,os
R='../..'
addrs=set()
for f in glob.glob(R+'/RecompOne.Runtime/**/*.cs',recursive=True)+[R+'/CrashBandicoot.Launcher/Recomp/CrashBandicoot.json']:
    for h in re.findall(r'(?:0x|")(80[0-9A-Fa-f]{6})\b',open(f,encoding='utf-8',errors='ignore').read()): addrs.add(int(h,16))
# instruction-level map for addresses inside matched funcs
fsz={a:len(tu[a])*4 for a in fu}
def map_addr(v):
    if v in m: return m[v],'func'
    if v in dmap: return dmap[v],'data'
    for a in fu:
        if a<=v<a+fsz[a] and a in m and tu[a]==te[m[a]]: return m[a]+(v-a),'inside'
    return None,None
res=collections.Counter(); miss=[]
for v in sorted(addrs):
    r,k=map_addr(v); res[k]+=1
    if r is None: miss.append(hex(v))
print('runtime/config addrs',len(addrs),dict(res))
print('unmapped',miss)
