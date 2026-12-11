# Python research PoCs (reference only)

These are the original scripts used to work out the formats. The supported implementation is the
.NET code in `src/`. They are kept because they document how each finding was reached.

| Script | What it does |
|---|---|
| `godfs.py` | Maps the GOD/SVOD data files to a flat stream and lists/extracts the XDVDFS tree. `python godfs.py <...\DefaultPackage.data> list` |
| `becname.py` | The BEC name hash, plus filename recovery by matching path strings from scripts and the XBE against the archive table. Expects `disc/gladius.bec`, `disc/default.xbe` and decompressed payloads in `bec_out/` in the working directory. |
| `xbe.py` | Minimal XBE section loader (VA ↔ file offset). |
| `findbec.py` | Byte-pattern search, xref search and disassembly over the XBE (needs `capstone`). This is how the archive lookup (VA 0x1FA680) and hash (VA 0x2251A0) were found. |
| `chunks.py` | Walks `PTTP` / `VERS` chunk headers. |

Run with a virtualenv; `findbec.py` needs `pip install capstone`.
