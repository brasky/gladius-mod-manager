"""Emulator access probe / tracer for the Gladius XBE signature-verify RE.

Modes:
  probe   - find Emu.exe, OpenProcess, enumerate modules, read our patched DLL in memory.
            Validates we can touch the process at all (no debug attach yet).

Run with:  python -I emudbg.py probe
The emulator (Gladius) must be running.
"""
import sys, ctypes as C
from ctypes import wintypes as W

k32 = C.WinDLL("kernel32", use_last_error=True)
psapi = C.WinDLL("psapi", use_last_error=True)

k32.CreateToolhelp32Snapshot.restype = W.HANDLE
k32.CreateToolhelp32Snapshot.argtypes = [W.DWORD, W.DWORD]
k32.OpenProcess.restype = W.HANDLE
k32.OpenProcess.argtypes = [W.DWORD, W.BOOL, W.DWORD]
k32.CloseHandle.argtypes = [W.HANDLE]
k32.ReadProcessMemory.restype = W.BOOL
k32.ReadProcessMemory.argtypes = [W.HANDLE, C.c_void_p, C.c_void_p, C.c_size_t, C.POINTER(C.c_size_t)]
psapi.EnumProcessModulesEx.restype = W.BOOL
psapi.EnumProcessModulesEx.argtypes = [W.HANDLE, C.c_void_p, W.DWORD, C.POINTER(W.DWORD), W.DWORD]
psapi.GetModuleFileNameExW.argtypes = [W.HANDLE, C.c_void_p, W.LPWSTR, W.DWORD]

TH32CS_SNAPPROCESS = 0x2
PROCESS_QUERY_INFORMATION = 0x0400
PROCESS_VM_READ = 0x0010
LIST_MODULES_ALL = 0x03

class PROCESSENTRY32(C.Structure):
    _fields_ = [("dwSize", W.DWORD), ("cntUsage", W.DWORD), ("th32ProcessID", W.DWORD),
                ("th32DefaultHeapID", C.POINTER(C.c_ulong)), ("th32ModuleID", W.DWORD),
                ("cntThreads", W.DWORD), ("th32ParentProcessID", W.DWORD),
                ("pcPriClassBase", C.c_long), ("dwFlags", W.DWORD), ("szExeFile", C.c_char * 260)]

def find_pids(name):
    snap = k32.CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0)
    pe = PROCESSENTRY32(); pe.dwSize = C.sizeof(PROCESSENTRY32)
    out = []
    if k32.Process32First(snap, C.byref(pe)):
        while True:
            if pe.szExeFile.decode(errors="replace").lower() == name.lower():
                out.append(pe.th32ProcessID)
            if not k32.Process32Next(snap, C.byref(pe)): break
    k32.CloseHandle(snap)
    return out

def modules(h):
    arr = (C.c_void_p * 2048)()
    need = W.DWORD()
    if not psapi.EnumProcessModulesEx(h, arr, C.sizeof(arr), C.byref(need), LIST_MODULES_ALL):
        return []
    n = need.value // C.sizeof(C.c_void_p)
    out = []
    for i in range(n):
        base = arr[i]
        buf = C.create_unicode_buffer(260)
        psapi.GetModuleFileNameExW(h, base, buf, 260)
        out.append((base, buf.value))
    return out

def rpm(h, addr, n):
    buf = (C.c_ubyte * n)()
    got = C.c_size_t()
    ok = k32.ReadProcessMemory(h, C.c_void_p(addr), buf, n, C.byref(got))
    return bytes(buf[:got.value]) if ok else None

def probe():
    pids = find_pids("Emu.exe")
    print("Emu.exe PIDs:", pids)
    if not pids:
        print("  emulator not running — launch Gladius first."); return
    for pid in pids:
        h = k32.OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, False, pid)
        if not h:
            print(f"  PID {pid}: OpenProcess FAILED err={C.get_last_error()}"); continue
        print(f"  PID {pid}: OpenProcess OK")
        mods = modules(h)
        xefu = [(b, p) for b, p in mods if "xefu_69c41281" in p.lower()]
        xeo3 = [(b, p) for b, p in mods if "\\xeo3_" in p.lower()]
        print(f"    modules: {len(mods)} total; xefu_69c41281 hits={len(xefu)}; xeo3 hits={len(xeo3)}")
        for b, p in xefu:
            print(f"    xefu base={b:#018x}  {p}")
            # read our two gate sites: digest 0x34b5c (should be EB now), header 0x356bd (should be 75)
            d = rpm(h, b + 0x34b5c, 1); hh = rpm(h, b + 0x356bd, 1)
            print(f"      @0x34b5c (digest jne/jmp) = {d.hex() if d else 'READ FAIL'} ; @0x356bd (header jne) = {hh.hex() if hh else 'READ FAIL'}")
        for b, p in xeo3[:2]:
            print(f"    xeo3 base={b:#018x}  {p}")
        k32.CloseHandle(h)

k32.DebugActiveProcess.argtypes = [W.DWORD]
k32.DebugActiveProcess.restype = W.BOOL
k32.DebugActiveProcessStop.argtypes = [W.DWORD]
k32.DebugSetProcessKillOnExit.argtypes = [W.BOOL]
k32.WaitForDebugEvent.argtypes = [C.c_void_p, W.DWORD]
k32.WaitForDebugEvent.restype = W.BOOL
k32.ContinueDebugEvent.argtypes = [W.DWORD, W.DWORD, W.DWORD]

DBG_CONTINUE = 0x00010002
DBG_EXCEPTION_NOT_HANDLED = 0x80010001

def candebug():
    pids = find_pids("Emu.exe")
    if not pids:
        print("emulator not running."); return
    pid = pids[0]
    if not k32.DebugActiveProcess(pid):
        print(f"DebugActiveProcess FAILED err={C.get_last_error()} (0x{C.get_last_error():x}) — attach not permitted."); return
    k32.DebugSetProcessKillOnExit(False)
    print(f"DebugActiveProcess OK on PID {pid}. Draining initial debug events...")
    buf = (C.c_ubyte * 192)()
    seen = 0
    for _ in range(400):
        if not k32.WaitForDebugEvent(buf, 300):
            break
        code = int.from_bytes(bytes(buf[0:4]), "little")
        tid = int.from_bytes(bytes(buf[8:12]), "little")
        seen += 1
        # 3=CREATE_PROCESS,6=LOAD_DLL,2=CREATE_THREAD,1=EXCEPTION,5=EXIT_PROCESS
        if code == 1:
            exc = int.from_bytes(bytes(buf[16:20]), "little")
            k32.ContinueDebugEvent(pid, tid, DBG_EXCEPTION_NOT_HANDLED)
        else:
            k32.ContinueDebugEvent(pid, tid, DBG_CONTINUE)
        if code == 3:
            print("  got CREATE_PROCESS event — attach fully live.")
        if seen >= 60:
            break
    print(f"  drained {seen} events. Detaching (game keeps running)...")
    ok = k32.DebugActiveProcessStop(pid)
    print(f"  DebugActiveProcessStop: {'OK' if ok else 'FAIL err=%d'%C.get_last_error()}")

def dump():
    """Dump Emu.exe code regions (from the running process) for offline RE."""
    pids = find_pids("Emu.exe")
    if not pids:
        print("emulator not running."); return
    h = k32.OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, False, pids[0])
    mods = modules(h)
    emu = [b for b, p in mods if p.lower().endswith("\\emu.exe")][0]
    print(f"Emu.exe base {emu:#x}")
    # regions (RVA start, length): the signature util+loader, and the verify cluster
    regions = [(0x1000, 0x3000), (0x7c000, 0x6000), (0x188000, 0x3000)]
    out = open("emu_code.bin", "wb")
    for rva, ln in regions:
        data = rpm(h, emu + rva, ln) or b""
        out.write(rva.to_bytes(8, "little") + len(data).to_bytes(4, "little") + data)
        print(f"  dumped Emu+{rva:#x} .. +{rva+ln:#x} ({len(data)} bytes)")
    out.close()
    k32.CloseHandle(h)
    print("wrote emu_code.bin")

def waitpark(timeout=60):
    """Return 0 once Emu.exe is running and parked at the xefu spin (EB FE), else 1."""
    import time
    SPIN_RVA = 0x362b6
    t0 = time.time()
    while time.time() - t0 < timeout:
        pids = find_pids("Emu.exe")
        if pids:
            h = k32.OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, False, pids[0])
            if h:
                mods = modules(h)
                xefu = [b for b, p in mods if "xefu_69c41281" in p.lower()]
                if xefu:
                    b = rpm(h, xefu[0] + SPIN_RVA, 2)
                    k32.CloseHandle(h)
                    if b == b"\xeb\xfe":
                        print("parked."); return 0
                else:
                    k32.CloseHandle(h)
        time.sleep(0.5)
    print("waitpark timeout"); return 1

if __name__ == "__main__":
    mode = sys.argv[1] if len(sys.argv) > 1 else "probe"
    if mode == "probe": probe()
    elif mode == "candebug": candebug()
    elif mode == "dump": dump()
    elif mode == "waitpark": sys.exit(waitpark())
    else: print("unknown mode", mode)
