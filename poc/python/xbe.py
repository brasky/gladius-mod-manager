"""Minimal XBE loader: maps sections to virtual addresses."""
import struct

XOR_EP_RETAIL = 0xA8FC57AB
XOR_KT_RETAIL = 0x5B6D40B6


class Xbe:
    def __init__(self, path):
        self.raw = open(path, 'rb').read()
        r = self.raw
        self.base = struct.unpack_from('<I', r, 0x104)[0]
        n_sec, sec_addr = struct.unpack_from('<II', r, 0x11C)
        self.entry = struct.unpack_from('<I', r, 0x128)[0] ^ XOR_EP_RETAIL
        self.kthunk = struct.unpack_from('<I', r, 0x158)[0] ^ XOR_KT_RETAIL
        self.sections = []
        off = sec_addr - self.base
        for i in range(n_sec):
            flags, va, vsize, raddr, rsize, name_addr = struct.unpack_from('<IIIIII', r, off + i * 56)
            no = name_addr - self.base
            name = r[no:r.index(b'\0', no)].decode()
            self.sections.append((name, va, vsize, raddr, rsize, flags))

    def va2off(self, va):
        for name, sva, vs, ra, rs, fl in self.sections:
            if sva <= va < sva + rs:
                return ra + (va - sva)
        return None

    def off2va(self, off):
        for name, sva, vs, ra, rs, fl in self.sections:
            if ra <= off < ra + rs:
                return sva + (off - ra)
        return None

    def read(self, va, n):
        o = self.va2off(va)
        return self.raw[o:o + n]


if __name__ == '__main__':
    import sys
    x = Xbe(sys.argv[1])
    print('base', hex(x.base), 'entry', hex(x.entry), 'kthunk', hex(x.kthunk))
    for s in x.sections:
        print(f'{s[0]:<10} va={s[1]:#010x} vsize={s[2]:#09x} raw={s[3]:#09x} rsize={s[4]:#09x} flags={s[5]:#x}')
