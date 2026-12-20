# Disables Unity's "Player is already running" check in SRHK.exe by making the skip-jump unconditional.
# Verifies the exact surrounding bytes first; backs up to SRHK.exe.orig once. Usage: patch_single_instance.py <SRHK.exe>
import sys, shutil, os, pefile
exe = sys.argv[1]
VA = 0x5fa9a0
expect = bytes.fromhex("80b8e100000000" "7422")   # cmp byte [eax+0xe1],0 ; je +0x22
pe = pefile.PE(exe); base = pe.OPTIONAL_HEADER.ImageBase
off = pe.get_offset_from_rva(VA - base); pe.close()
data = bytearray(open(exe,'rb').read())
if data[off:off+7+2] == expect:
    if not os.path.exists(exe + ".orig"): shutil.copyfile(exe, exe + ".orig"); print("backup ->", exe + ".orig")
    data[off+7] = 0xEB   # je -> jmp
    open(exe,'wb').write(data); print("patched at file offset 0x%x" % (off+7))
elif data[off+7:off+9] == bytes([0xEB, 0x22]) and data[off:off+7] == expect[:7]:
    print("already patched")
else:
    sys.exit("unexpected bytes at %x: %s" % (off, data[off:off+9].hex()))
