import re, struct, sys
from capstone import Cs, CS_ARCH_X86, CS_MODE_32
from xbe import Xbe

x = Xbe('disc/default.xbe')
r = x.raw
md = Cs(CS_ARCH_X86, CS_MODE_32)


def dis(va, n=0x120, stop_ret=True):
    code = x.read(va, n)
    for ins in md.disasm(code, va):
        print(f'  {ins.address:08x}: {ins.mnemonic:<7} {ins.op_str}')
        if stop_ret and ins.mnemonic == 'ret':
            break


def find_func_start(va):
    # walk back to a likely prologue / int3 padding
    o = x.va2off(va)
    for k in range(o, o - 0x2000, -1):
        if r[k - 1] in (0xCC, 0xC3, 0x90) and r[k] in (0x55, 0x83, 0x8B, 0x56, 0x53, 0x51, 0x6A, 0x81, 0x57, 0x64, 0xA1):
            return x.off2va(k)
    return va


cmd = sys.argv[1]
if cmd == 'pat':
    pat = bytes.fromhex(sys.argv[2])
    for m in re.finditer(re.escape(pat), r):
        print(hex(m.start()), hex(x.off2va(m.start()) or 0))
elif cmd == 'xref':
    target = int(sys.argv[2], 16)
    pat = struct.pack('<I', target)
    for m in re.finditer(re.escape(pat), r):
        va = x.off2va(m.start())
        print('ref at', hex(va or 0))
elif cmd == 'dis':
    dis(int(sys.argv[2], 16), int(sys.argv[3], 16) if len(sys.argv) > 3 else 0x200, stop_ret=False)
elif cmd == 'func':
    va = find_func_start(int(sys.argv[2], 16))
    print('func start ~', hex(va))
    dis(va, int(sys.argv[3], 16) if len(sys.argv) > 3 else 0x200, stop_ret=False)
