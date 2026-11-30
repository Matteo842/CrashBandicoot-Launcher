import json,collections,sys
exec(open('scripts/match.py').read().split('# order fill')[0].replace("print(","(lambda *a,**k:None)("))
M=json.load(open('map.json')); m={int(a,16):int(b,16) for a,b in M['func'].items()}
votes=collections.defaultdict(collections.Counter)
for a,b in m.items():
    if tu[a]!=te[b]: continue
    i0=(a-BASE)//4; j0=(b-BASE)//4
    for k in range(len(tu[a])):
        x=U[i0+k]; y=E[j0+k]
        if x>>26==3 and y>>26==3:
            votes[0x80000000|((x&0x3ffffff)<<2)][0x80000000|((y&0x3ffffff)<<2)]+=1
added=0; conflict=[]
for ua,c in votes.items():
    eb,n=c.most_common(1)[0]
    if ua in m:
        if m[ua]!=eb: conflict.append((hex(ua),hex(m[ua]),hex(eb),n)); m[ua]=eb
    else: m[ua]=eb; added+=1
print('added',added,'conflicts',conflict[:10])
M['func']={hex(a):hex(b) for a,b in sorted(m.items())}; json.dump(M,open('map.json','w'),indent=0)
for a in sys.argv[1:]: print(a, M['func'].get('0x'+a.lower()), dict((hex(k),v) for k,v in votes.get(int(a,16),{}).items()))
