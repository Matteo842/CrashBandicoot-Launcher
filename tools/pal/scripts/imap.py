# instruction-level USA->EU address map + patch translator
import json,difflib,bisect,re,sys
exec(open('scripts/match.py').read().split('# order fill')[0].replace("print(","(lambda *a,**k:None)("))
M={int(a,16):int(b,16) for a,b in json.load(open('map.json'))['func'].items()}
keys=sorted(fu)
def full(w,a,b): return [norm(x) for x in w[(a-BASE)//4:(b-BASE)//4]]
def fend(f,a):
    i=bisect.bisect_right(f,a); return f[i] if i<len(f) else BASE+len(U)*4
cache={}
def imap(v):
    i=bisect.bisect_right(keys,v)-1
    if i<0: return None
    a=keys[i]
    if a not in M: return None
    b=M[a]
    if a not in cache:
        s=full(U,a,fend(fu,a)); t=full(E,b,fend(fe,b))
        mp={}
        for tag,i1,i2,j1,j2 in difflib.SequenceMatcher(None,s,t,autojunk=False).get_opcodes():
            if tag=='equal' or (tag=='replace' and i2-i1==j2-j1):
                for k in range(i2-i1): mp[i1+k]=j1+k
        cache[a]=mp
    k=(v-a)//4
    j=cache[a].get(k)
    return None if j is None else b+j*4+(v-a)%4
if __name__=='__main__':
    src=open(sys.argv[1],encoding='utf-8').read(); miss=set()
    def sub(mo):
        pre,h,suf=mo.group(1),mo.group(2),mo.group(3); v=int(h,16)
        if not (0x80010000<=v<0x80057000): return mo.group(0)
        r=imap(v)
        if r is None: miss.add(h); return mo.group(0)
        return pre+('%08X'%r)+suf
    out=re.sub(r'(func_|\bL|0x)([0-9A-Fa-f]{8})(u?)',sub,src)
    open(sys.argv[2],'w',encoding='utf-8',newline='\n').write(out)
    print('unmapped',sorted(miss))
