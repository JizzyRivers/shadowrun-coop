import sys, struct, pefile
from capstone import *
exe = sys.argv[1]; needle = sys.argv[2].encode()
pe = pefile.PE(exe); data = open(exe,'rb').read()
base = pe.OPTIONAL_HEADER.ImageBase
off = data.find(needle); assert off>=0
va = None
for s in pe.sections:
    if s.PointerToRawData <= off < s.PointerToRawData+s.SizeOfRawData:
        va = base + s.VirtualAddress + (off - s.PointerToRawData); print("string va %x in %s"%(va, s.Name))
pat = struct.pack('<I', va)
text = [s for s in pe.sections if s.Name.startswith(b'.text')][0]
t = data[text.PointerToRawData:text.PointerToRawData+text.SizeOfRawData]
tva = base+text.VirtualAddress
i=0
while True:
    i = t.find(pat,i)
    if i<0: break
    print("ref at va %x"%(tva+i)); 
    start=max(0,i-160)
    md=Cs(CS_ARCH_X86,CS_MODE_32)
    for ins in md.disasm(t[start:i+80], tva+start):
        print("  %x: %s %s"%(ins.address,ins.mnemonic,ins.op_str))
    i+=1
