"""Gladius (Xbox) BEC name hash: CRC-32 (reflected, poly 0xEDB88320), init 0, no xorout,
applied to the path lowercased with runs of '/' or '\\' collapsed into a single '/'."""
import binascii, os, re, struct, sys

BS = chr(92)


def normalize(p):
    out = []
    prev_sep = False
    for ch in p:
        if ch in '/' + BS:
            if not prev_sep:
                out.append('/')
            prev_sep = True
        else:
            out.append(ch.lower() if 'A' <= ch <= 'Z' else ch)
            prev_sep = False
    return ''.join(out)


def bec_hash(p):
    b = normalize(p).encode('latin-1', 'ignore')
    return (~binascii.crc32(b, 0xFFFFFFFF)) & 0xFFFFFFFF


def load_hashes(bec):
    d = open(bec, 'rb').read(0x10)
    n = struct.unpack_from('<I', d, 8)[0]
    t = open(bec, 'rb').read(0x10 + n * 16)
    return {struct.unpack_from('<I', t, 0x10 + i * 16)[0] for i in range(n)}


if __name__ == '__main__':
    hashes = load_hashes('disc/gladius.bec')
    rx = re.compile(rb'"([^"\r\n]{3,160}\.[A-Za-z0-9]{2,4})"')
    rx2 = re.compile(rb'([A-Za-z0-9_$\\/.\-]{3,160}\.(?:tok|tga|ptx|pax|scn|grd|pan|enc|scp|ma|wav|cut|txt|csv|sbt|fx|m3k|mood|ani|shd|pak|bin))', re.I)
    strs = set()
    for f in os.listdir('bec_out'):
        b = open('bec_out/' + f, 'rb').read()
        for m in rx.findall(b) + rx2.findall(b):
            strs.add(m.decode('latin-1'))
    xb = open('disc/default.xbe', 'rb').read()
    for m in rx2.findall(xb):
        strs.add(m.decode('latin-1'))
    print('candidate strings', len(strs))
    prefixes = ['', 'data/', 'textures/', 'levels/', 'data/levels/', 'data/textures/', 'data/encounters/',
                'data/config/', 'data/script/', 'data/mesh/', 'data/fx/']
    found = {}
    pre_hits = {}
    for s in strs:
        s2 = s
        for mac, rep in (('$d', 'data'), ('$t', 'data/textures'), ('$l', 'data/levels')):
            s2 = s2.replace(mac, rep)
        s2 = s2.lstrip('/' + BS)
        for p in prefixes:
            h = bec_hash(p + s2)
            if h in hashes and h not in found:
                found[h] = normalize(p + s2)
                pre_hits[p] = pre_hits.get(p, 0) + 1
    print('matched', len(found), 'of', len(hashes))
    print('prefix hits', pre_hits)
    for v in list(found.values())[:25]:
        print('  ', v)
    with open('names.txt', 'w', encoding='utf-8') as f:
        for h, v in sorted(found.items()):
            f.write(f'{h:08x} {v}\n')
