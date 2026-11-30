# Convert "jr reg -> table of `b <target>`" into a C# switch. Generic: scans the exe.
# usage: jrtables.py in.cs out.cs exe
import struct, re, sys

d = open(sys.argv[3], 'rb').read()[0x800:]
B = 0x80010000
W = lambda a: struct.unpack_from('<I', d, a - B)[0]
REG = ['Zero', 'At', 'V0', 'V1', 'A0', 'A1', 'A2', 'A3', 'T0', 'T1', 'T2', 'T3', 'T4', 'T5', 'T6', 'T7',
       'S0', 'S1', 'S2', 'S3', 'S4', 'S5', 'S6', 'S7', 'T8', 'T9', 'K0', 'K1', 'GP', 'SP', 'FP', 'RA']
tables = []
for a in range(B, B + len(d) - 16, 4):
    x = W(a)
    if x >> 26 == 0 and x & 0x3f == 8 and (x >> 21) & 31 != 31:
        ents = []
        b = a + 8
        while (W(b) >> 16) == 0x0401:
            off = W(b) & 0xffff
            off = off - 0x10000 if off & 0x8000 else off
            ents.append((b, b + 4 + off * 4))
            b += 8
        if ents:
            tables.append((a, REG[(x >> 21) & 31], ents))

lines = open(sys.argv[1], encoding='utf-8').read().replace('\r\n', '\n').split('\n')
IF = '        if ((int)0u >= 0) {'
out = []
i = 0
done = 0
while i < len(lines):
    mo = re.fullmatch(r'        Dispatcher\.Call\(c, m, c\.(\w+)\);', lines[i])
    if mo and i + 2 < len(lines) and lines[i + 1] == '        return;' and lines[i + 2] == IF:
        reg = mo.group(1)
        j = i + 2
        blocks = []
        while j < len(lines) and lines[j] == IF:
            k = j + 1
            pre = []
            while not lines[k].strip().startswith('goto '):
                pre.append(lines[k].strip())
                k += 1
            t = lines[k].strip()[5:-1]
            assert lines[k + 1] == '        }'
            k += 2
            n = 0
            while n < len(pre) and lines[k + n].strip() == pre[n]:
                n += 1
            if n == len(pre):
                k += n  # not-taken copy of the delay slot
            blocks.append((pre, t))
            j = k
        tg = [t for _, t in blocks]
        hit = None
        for a, r, ents in tables:
            if r == reg and ['L%08X' % e[1] for e in ents] == tg:
                hit = (a, ents)
        if hit:
            a, ents = hit
            out.append('        switch (c.%s)' % reg)
            out.append('        {')
            for (ea, _), (pre, t) in zip(ents, blocks):
                out.append('            case 0x%08Xu: %sgoto %s;' % (ea, ''.join(x + ' ' for x in pre), t))
            fall = ents[-1][0] + 8  # index n: falls through past the last `b`
            fl = 'L%08X' % fall
            out.append('            case 0x%08Xu: goto %s;' % (fall, fl))
            out.append('            default: Dispatcher.Call(c, m, c.%s); return;' % reg)
            out.append('        }')
            if lines[j].strip() != fl + ': ;':
                out.append('        %s: ;' % fl)
            print('table', hex(a), reg, len(ents), file=sys.stderr)
            done += 1
            i = j
            continue
        print('unmatched', reg, tg[:3], file=sys.stderr)
    out.append(lines[i])
    i += 1
print('converted', done, 'of', len(tables), file=sys.stderr)
open(sys.argv[2], 'w', encoding='utf-8', newline='\n').write('\n'.join(out))
