"""Read-only access to an Xbox 360 GOD (SVOD) container holding an OG Xbox XDVDFS image.

Layout of each DataNNNN file (0xA1C4000 bytes):
  [master hash block 0x1000]
  0xCB x ( [sub hash block 0x1000] + 0xCC data blocks of 0x1000 )
Logical stream = concatenation of all data blocks. XDVDFS volume descriptor
sits at logical offset 0, which corresponds to disc offset 0x10000 (sector 32).
"""
import os, struct, sys

BLK = 0x1000
PER_GROUP = 0xCC
GROUPS_PER_FILE = 0xCB
BLOCKS_PER_FILE = PER_GROUP * GROUPS_PER_FILE
SECTOR = 0x800
DESC_SECTOR = 32


class GodImage:
    def __init__(self, data_dir):
        self.files = sorted(os.path.join(data_dir, f) for f in os.listdir(data_dir) if f.startswith("Data"))
        self.handles = [open(f, "rb") for f in self.files]
        hdr = open(os.path.join(os.path.dirname(data_dir.rstrip("/\\")), "DefaultPackage"), "rb").read(0x400)
        # SVOD volume descriptor @0x379: start_data_block is 24-bit LE at 0x395
        self.start_block = hdr[0x395] | hdr[0x396] << 8 | hdr[0x397] << 16

    def _phys(self, block):
        fi, b = divmod(block, BLOCKS_PER_FILE)
        g, gb = divmod(b, PER_GROUP)
        off = BLK + g * (BLK + PER_GROUP * BLK) + BLK + gb * BLK
        return fi, off

    def read_logical(self, off, size):
        out = bytearray()
        while size > 0:
            block, inner = divmod(off, BLK)
            n = min(size, BLK - inner)
            fi, p = self._phys(block)
            h = self.handles[fi]
            h.seek(p + inner)
            out += h.read(n)
            off += n
            size -= n
        return bytes(out)

    def read_disc(self, off, size):
        # Enhanced-GDF SVOD: disc sector N lives at logical sector N - 2*start_block + 2
        return self.read_logical(off - (2 * self.start_block - 2) * SECTOR, size)


def parse_dir(img, sector, size, path=""):
    data = img.read_disc(sector * SECTOR, size)
    entries = []
    seen = set()

    def walk(off_dwords):
        off = off_dwords * 4
        if off in seen or off + 14 > len(data):
            return
        seen.add(off)
        left, right, start, fsize, attr, nlen = struct.unpack_from("<HHIIBB", data, off)
        if left == 0xFFFF:
            return
        name = data[off + 14: off + 14 + nlen].decode("latin-1")
        if left:
            walk(left)
        entries.append((name, start, fsize, attr))
        if right:
            walk(right)

    walk(0)
    for name, start, fsize, attr in entries:
        full = f"{path}/{name}"
        if attr & 0x10:
            yield (full, start, fsize, True)
            yield from parse_dir(img, start, fsize, full)
        else:
            yield (full, start, fsize, False)


def open_image(data_dir):
    img = GodImage(data_dir)
    desc = img.read_logical(0, SECTOR)
    assert desc[:20] == b"MICROSOFT*XBOX*MEDIA", desc[:20]
    root_sector, root_size = struct.unpack_from("<II", desc, 20)
    return img, root_sector, root_size


if __name__ == "__main__":
    data_dir = sys.argv[1]
    img, rs, rsz = open_image(data_dir)
    mode = sys.argv[2] if len(sys.argv) > 2 else "list"
    if mode == "list":
        for full, start, size, isdir in parse_dir(img, rs, rsz):
            print(f"{'D' if isdir else 'F'} {size:>11} {start:>8} {full}")
    elif mode == "extract":
        out = sys.argv[3]
        filt = sys.argv[4] if len(sys.argv) > 4 else None
        for full, start, size, isdir in parse_dir(img, rs, rsz):
            if isdir or (filt and filt.lower() not in full.lower()):
                continue
            dst = os.path.join(out, full.lstrip("/"))
            os.makedirs(os.path.dirname(dst), exist_ok=True)
            with open(dst, "wb") as f:
                pos = start * SECTOR
                left = size
                while left:
                    n = min(left, 16 << 20)
                    f.write(img.read_disc(pos, n))
                    pos += n
                    left -= n
            print("extracted", full)
