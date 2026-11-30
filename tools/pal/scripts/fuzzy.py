import json,difflib,sys
exec(open('scripts/match.py').read().split('# order fill')[0].replace("print(","(lambda *a,**k:None)("))
M=json.load(open('map.json'))['func']; m={int(a,16):int(b,16) for a,b in M.items()}
used=set(m.values())
ue=[a for a in fe if a not in used]
for a in [int(x,16) for x in sys.argv[1:]]:
    s=tu[a]; best=[]
    for b in ue:
        t=te[b]
        if abs(len(t)-len(s))>max(8,len(s)//3): continue
        r=difflib.SequenceMatcher(None,s,t,autojunk=False).ratio(); best.append((r,b,len(t)))
    best.sort(reverse=True)
    print(hex(a),len(s),[(round(r,2),hex(b),n) for r,b,n in best[:3]])
