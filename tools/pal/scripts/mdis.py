import sys,struct,capstone
exe={'us':'us/SCUS_949.00','eu':'eu/SCES_003.44'}[sys.argv[1]]
d=open(exe,'rb').read()[0x800:]; BASE=0x80010000
md=capstone.Cs(capstone.CS_ARCH_MIPS,capstone.CS_MODE_MIPS32+capstone.CS_MODE_LITTLE_ENDIAN)
if sys.argv[2]=='callers':
    t=int(sys.argv[3],16)
    for i in range(0,len(d),4):
        x=struct.unpack_from('<I',d,i)[0]
        if x>>26==3 and (0x80000000|((x&0x3ffffff)<<2))==t: print(hex(BASE+i))
    sys.exit()
a=int(sys.argv[2],16); n=int(sys.argv[3])
for ins in md.disasm(d[a-BASE:a-BASE+n*4],a): print(hex(ins.address),ins.mnemonic,ins.op_str)
