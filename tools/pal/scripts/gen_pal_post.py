# Build EU main.cs post-pass: translated USA hunks that match + EU Duff labels/switches.
import re,sys
src=open(sys.argv[1],encoding='utf-8').read().replace('\r\n','\n')
patch=open('main.pal.patch',encoding='utf-8').read()
hunks=re.split(r'\n(?=@@ )',patch)[1:]
ok=[];bad=[]
for i,h in enumerate(hunks,1):
    old=[];new=[]
    for l in h.split('\n')[1:]:
        if not l or l[0]==chr(92): continue
        t,b=l[0],l[1:]
        if t in ' -': old.append(b)
        if t in ' +': new.append(b)
    o='\n'.join(old); n='\n'.join(new)
    if src.count(o)==1: src=src.replace(o,n); ok.append(i)
    else: bad.append((i,src.count(o)))
print('applied',ok,'failed',bad,file=sys.stderr)
def once(a,b):
    global src
    c=src.count(a)
    if c!=1: raise SystemExit(f'anchor x{c}: {a[:80]!r}')
    src=src.replace(a,b)
# Duff sites (EU 80034038 / 800340AC / 80034148): at==4 only, targets base-stride and base.
def site(base, cases):
    global src
    key=f'        c.S4 = c.S4 + 0x{base:04X}u;\n'
    i=src.index(key); j=src.index('        Dispatcher.Call(c, m, c.S4);\n        return;\n',i)
    sw='        switch (c.S4)\n        {\n'+''.join(f'            case 0x{a}u: goto L{a};\n' for a in cases)+'            default: Dispatcher.Call(c, m, c.S4); return;\n        }\n'
    src=src[:j]+sw+src[j+len('        Dispatcher.Call(c, m, c.S4);\n        return;\n'):]
def label_before(after_label, line, addr, nth=1):
    """insert L<addr> before the nth occurrence of `line` after `after_label`."""
    global src
    if ('        L'+addr+': ;'+chr(10)) in src: return
    i=src.index(f'        {after_label}: ;\n')
    for _ in range(nth): i=src.index(line,i)+1
    i-=1
    src=src[:i]+f'        L{addr}: ;\n'+src[i:]
site(0x4058,['80034048','80034058']); site(0x40F0,['800340C8','800340F0']); site(0x418C,['80034164','8003418C'])
label_before('L80034040','        c.S3 = m.ReadU32((c.T6 + 0x4u));\n','80034048')
label_before('L80034040','        c.T6 = c.T6 + c.At;\n','80034058')
label_before('L800340B4','        c.T9 = m.ReadU32((c.T6 + 0x4u));\n','800340C8')
label_before('L800340B4','        m.WriteU16(c.S1, (ushort)c.S2);\n','800340F0')
label_before('L80034150','        c.T9 = m.ReadU32((c.T6 + 0x2u));\n','80034164')
label_before('L80034150','        c.T6 = c.T6 + c.At;\n','8003418C')
open(sys.argv[2],'w',encoding='utf-8',newline='\n').write(src)
