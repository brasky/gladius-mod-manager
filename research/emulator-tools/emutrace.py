"""Single-step tracer to find the recompiled XBE signature-verify block at runtime.

Prereq: the xefu DLL has a spin-wait (EB FE) patched at file 0x356b6 (host va 0x1800362b6),
so booting Gladius parks the loader thread at the verify entry. Then:

    python -I emutrace.py

It attaches, breaks into the spinning thread via a temporary INT3, restores the original
jmp, and single-steps from 0x1800362b6 until control reaches the verify block (a fresh xefu
address reached after the xeo3 resolver). It logs the instruction-pointer trail with module
tags, then clears the spin and detaches so the game boots. Offline we disassemble the verify.
"""
import os
import sys, ctypes as C
from ctypes import wintypes as W
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import emudbg as E

k32 = E.k32
psapi = E.psapi

PROCESS_FLAGS = 0x0400 | 0x0010 | 0x0020 | 0x0008  # QUERY_INFO|VM_READ|VM_WRITE|VM_OPERATION
THREAD_FLAGS = 0x0002 | 0x0008 | 0x0010 | 0x0040   # SUSPEND|GET_CTX|SET_CTX|QUERY_INFO
DBG_CONTINUE = 0x00010002
DBG_NOT_HANDLED = 0x80010001
EXC_BREAKPOINT = 0x80000003
EXC_SINGLE_STEP = 0x80000004
CONTEXT_CI = 0x00100003  # AMD64 | CONTROL | INTEGER

k32.OpenThread.restype = W.HANDLE
k32.OpenThread.argtypes = [W.DWORD, W.BOOL, W.DWORD]
k32.WriteProcessMemory.restype = W.BOOL
k32.WriteProcessMemory.argtypes = [W.HANDLE, C.c_void_p, C.c_void_p, C.c_size_t, C.POINTER(C.c_size_t)]
k32.FlushInstructionCache.argtypes = [W.HANDLE, C.c_void_p, C.c_size_t]
k32.GetThreadContext.restype = W.BOOL
k32.GetThreadContext.argtypes = [W.HANDLE, C.c_void_p]
k32.SetThreadContext.restype = W.BOOL
k32.SetThreadContext.argtypes = [W.HANDLE, C.c_void_p]
psapi.GetModuleInformation.argtypes = [W.HANDLE, C.c_void_p, C.c_void_p, W.DWORD]

class M128A(C.Structure):
    _fields_ = [("Low", C.c_ulonglong), ("High", C.c_longlong)]

class CONTEXT(C.Structure):
    _fields_ = [
        ("P1Home", C.c_ulonglong), ("P2Home", C.c_ulonglong), ("P3Home", C.c_ulonglong),
        ("P4Home", C.c_ulonglong), ("P5Home", C.c_ulonglong), ("P6Home", C.c_ulonglong),
        ("ContextFlags", C.c_uint32), ("MxCsr", C.c_uint32),
        ("SegCs", C.c_uint16), ("SegDs", C.c_uint16), ("SegEs", C.c_uint16),
        ("SegFs", C.c_uint16), ("SegGs", C.c_uint16), ("SegSs", C.c_uint16),
        ("EFlags", C.c_uint32),
        ("Dr0", C.c_ulonglong), ("Dr1", C.c_ulonglong), ("Dr2", C.c_ulonglong),
        ("Dr3", C.c_ulonglong), ("Dr6", C.c_ulonglong), ("Dr7", C.c_ulonglong),
        ("Rax", C.c_ulonglong), ("Rcx", C.c_ulonglong), ("Rdx", C.c_ulonglong), ("Rbx", C.c_ulonglong),
        ("Rsp", C.c_ulonglong), ("Rbp", C.c_ulonglong), ("Rsi", C.c_ulonglong), ("Rdi", C.c_ulonglong),
        ("R8", C.c_ulonglong), ("R9", C.c_ulonglong), ("R10", C.c_ulonglong), ("R11", C.c_ulonglong),
        ("R12", C.c_ulonglong), ("R13", C.c_ulonglong), ("R14", C.c_ulonglong), ("R15", C.c_ulonglong),
        ("Rip", C.c_ulonglong),
        ("FltSave", C.c_ubyte * 512),
        ("Vr", M128A * 26), ("VectorControl", C.c_ulonglong),
        ("DebugControl", C.c_ulonglong), ("LastBranchToRip", C.c_ulonglong),
        ("LastBranchFromRip", C.c_ulonglong), ("LastExcToRip", C.c_ulonglong), ("LastExcFromRip", C.c_ulonglong),
    ]

def make_ctx():
    raw = (C.c_ubyte * (C.sizeof(CONTEXT) + 16))()
    addr = (C.addressof(raw) + 15) & ~15
    ctx = CONTEXT.from_address(addr)
    ctx.ContextFlags = CONTEXT_CI
    return ctx, addr, raw  # keep raw alive

class THREADENTRY32(C.Structure):
    _fields_ = [("dwSize", W.DWORD), ("cntUsage", W.DWORD), ("th32ThreadID", W.DWORD),
                ("th32OwnerProcessID", W.DWORD), ("tpBasePri", C.c_long),
                ("tpDeltaPri", C.c_long), ("dwFlags", W.DWORD)]

def thread_ids(pid):
    snap = k32.CreateToolhelp32Snapshot(0x4, 0)
    te = THREADENTRY32(); te.dwSize = C.sizeof(THREADENTRY32)
    out = []
    if k32.Thread32First(snap, C.byref(te)):
        while True:
            if te.th32OwnerProcessID == pid:
                out.append(te.th32ThreadID)
            if not k32.Thread32Next(snap, C.byref(te)): break
    k32.CloseHandle(snap)
    return out

def modinfo(h):
    arr = (C.c_void_p * 2048)(); need = W.DWORD()
    psapi.EnumProcessModulesEx(h, arr, C.sizeof(arr), C.byref(need), 0x03)
    n = need.value // C.sizeof(C.c_void_p)
    mi = (C.c_ulonglong * 3)()
    mods = []
    for i in range(n):
        base = arr[i]
        buf = C.create_unicode_buffer(260); psapi.GetModuleFileNameExW(h, base, buf, 260)
        psapi.GetModuleInformation(h, C.c_void_p(base), C.byref(mi), C.sizeof(mi))
        mods.append((base, mi[1], buf.value))  # base, SizeOfImage, path
    return mods

SPIN_RVA = 0x362b6               # host va 0x1800362b6 - imagebase
ORIG5 = bytes.fromhex("e9e9eeffff")

def tag(rip, mods, xefu):
    for base, size, path in mods:
        if base <= rip < base + size:
            name = path.rsplit("\\", 1)[-1]
            off = rip - base
            if base == xefu: return f"xefu+{off:#07x}"
            if name.startswith("xeo3"): return f"xeo3[{name[:16]}]+{off:#x}"
            return f"{name[:14]}+{off:#x}"
    return f"?{rip:#x}"

def main():
    pids = E.find_pids("Emu.exe")
    if not pids:
        print("emulator not running — launch the spin-patched Gladius first."); return
    pid = pids[0]
    h = k32.OpenProcess(PROCESS_FLAGS, False, pid)
    mods = modinfo(h)
    xefu = [b for b, s, p in mods if "xefu_69c41281" in p.lower()][0]
    spin = xefu + SPIN_RVA
    cur = E.rpm(h, spin, 2)
    print(f"xefu base {xefu:#x}; spin site {spin:#x} currently = {cur.hex()} (expect ebfe if parked)")
    if cur != b"\xeb\xfe":
        print("  NOT parked at spin. Aborting."); return

    if not k32.DebugActiveProcess(pid):
        print("DebugActiveProcess failed", C.get_last_error()); return
    k32.DebugSetProcessKillOnExit(False)
    buf = (C.c_ubyte * 192)()
    # drain initial attach events
    for _ in range(500):
        if not k32.WaitForDebugEvent(buf, 200): break
        code = int.from_bytes(bytes(buf[0:4]), "little"); tid = int.from_bytes(bytes(buf[8:12]), "little")
        k32.ContinueDebugEvent(pid, tid, DBG_CONTINUE if code != 1 else DBG_NOT_HANDLED)

    # break into the spinning thread with a temporary INT3 at the spin site
    one = (C.c_ubyte * 1)(0xCC); got = C.c_size_t()
    k32.WriteProcessMemory(h, C.c_void_p(spin), one, 1, C.byref(got))
    k32.FlushInstructionCache(h, C.c_void_p(spin), 1)

    tid = None
    for _ in range(2000):
        if not k32.WaitForDebugEvent(buf, 3000):
            print("timeout waiting for INT3 break"); break
        code = int.from_bytes(bytes(buf[0:4]), "little"); etid = int.from_bytes(bytes(buf[8:12]), "little")
        if code == 1:
            ecode = int.from_bytes(bytes(buf[16:20]), "little")
            eaddr = int.from_bytes(bytes(buf[32:40]), "little")
            if ecode == EXC_BREAKPOINT and eaddr == spin:
                tid = etid; break
            k32.ContinueDebugEvent(pid, etid, DBG_NOT_HANDLED); continue
        k32.ContinueDebugEvent(pid, etid, DBG_CONTINUE)
    if tid is None:
        print("never hit the spin breakpoint"); k32.DebugActiveProcessStop(pid); return
    print(f"broke in on tid {tid} at verify entry.")

    # restore original jmp, set Rip back to spin; read guest base from r15
    CTX_DR = 0x00100013  # AMD64 | CONTROL | INTEGER | DEBUG_REGISTERS
    orig = (C.c_ubyte * 5).from_buffer_copy(ORIG5)
    k32.WriteProcessMemory(h, C.c_void_p(spin), orig, 5, C.byref(got))
    k32.FlushInstructionCache(h, C.c_void_p(spin), 5)
    ht = k32.OpenThread(THREAD_FLAGS, False, tid)
    ctx, caddr, _raw = make_ctx()
    emu_base = [b for b, s, p in mods if p.lower().endswith("\\emu.exe")][0]
    emu_size = [s for b, s, p in mods if b == emu_base][0]
    def emu_off(a): return (a - emu_base) if emu_base <= a < emu_base + emu_size else None
    SHA1_INIT = emu_base + 0x1764

    # set a software breakpoint at SHA1_Init entry; its [rsp] is the real verify-driver caller
    sha_orig = E.rpm(h, SHA1_INIT, 1)
    k32.WriteProcessMemory(h, C.c_void_p(SHA1_INIT), (C.c_ubyte*1)(0xCC), 1, C.byref(got))
    k32.FlushInstructionCache(h, C.c_void_p(SHA1_INIT), 1)
    ctx.ContextFlags = CTX_DR
    k32.GetThreadContext(ht, C.c_void_p(caddr))
    ctx.Rip = spin
    ctx.EFlags &= ~0x100
    ctx.ContextFlags = CTX_DR
    k32.SetThreadContext(ht, C.c_void_p(caddr))
    k32.ContinueDebugEvent(pid, tid, DBG_CONTINUE)

    # catch SHA1_Init breakpoint, capture the call-chain from the stack
    captured = None
    for _ in range(200):
        if not k32.WaitForDebugEvent(buf, 8000):
            print("timeout waiting for SHA1_Init"); break
        code = int.from_bytes(bytes(buf[0:4]), "little"); etid = int.from_bytes(bytes(buf[8:12]), "little")
        if code != 1:
            k32.ContinueDebugEvent(pid, etid, DBG_CONTINUE); continue
        ecode = int.from_bytes(bytes(buf[16:20]), "little")
        eaddr = int.from_bytes(bytes(buf[32:40]), "little")
        if ecode == EXC_BREAKPOINT and eaddr == SHA1_INIT:
            hct = k32.OpenThread(THREAD_FLAGS, False, etid)
            ctx.ContextFlags = CTX_DR
            k32.GetThreadContext(hct, C.c_void_p(caddr))
            rsp = ctx.Rsp
            stack = E.rpm(h, rsp, 0x100) or b""
            chain = [(i, emu_off(int.from_bytes(stack[i:i+8], "little")))
                     for i in range(0, len(stack), 8)]
            chain = [(i, o) for i, o in chain if o is not None]
            print(f"SHA1_Init hit. rcx(ctx)={ctx.Rcx:#x}  caller chain (Emu+off):")
            for soff, o in chain[:10]:
                print(f"   [rsp+{soff:#x}] -> Emu+{o:#x}")
            digest = ctx.Rcx + 4           # SHA-1 state h0..h4 at ctx+4..+0x18
            # restore SHA1_Init byte, re-run init, and watch READS of the digest buffer
            k32.WriteProcessMemory(h, C.c_void_p(SHA1_INIT), (C.c_ubyte*1).from_buffer_copy(sha_orig), 1, C.byref(got))
            k32.FlushInstructionCache(h, C.c_void_p(SHA1_INIT), 1)
            ctx.Rip = SHA1_INIT
            ctx.Dr0 = digest
            ctx.Dr7 = 0x1 | (0b11 << 16) | (0b11 << 18)   # L0, RW=read/write, LEN=4
            ctx.ContextFlags = CTX_DR
            k32.SetThreadContext(hct, C.c_void_p(caddr))
            captured = (hct, etid, digest)
            k32.ContinueDebugEvent(pid, etid, DBG_CONTINUE)
            break
        k32.ContinueDebugEvent(pid, etid, DBG_NOT_HANDLED if ecode not in (EXC_BREAKPOINT, EXC_SINGLE_STEP) else DBG_CONTINUE)

    # collect accesses to the digest; hashing code is Emu+0x1700..0x2300, anything else = the consumer/compare
    consumers = []
    if captured:
        hct, mytid, digest = captured
        print(f"watching digest buffer {digest:#x} for the compare...")
        for _ in range(8000):
            if not k32.WaitForDebugEvent(buf, 8000):
                print("digest-watch timeout"); break
            code = int.from_bytes(bytes(buf[0:4]), "little"); etid = int.from_bytes(bytes(buf[8:12]), "little")
            if code != 1:
                k32.ContinueDebugEvent(pid, etid, DBG_CONTINUE); continue
            ecode = int.from_bytes(bytes(buf[16:20]), "little")
            if ecode != EXC_SINGLE_STEP or etid != mytid:
                k32.ContinueDebugEvent(pid, etid, DBG_NOT_HANDLED); continue
            ctx.ContextFlags = CTX_DR
            k32.GetThreadContext(hct, C.c_void_p(caddr))
            rip = ctx.Rip; o = emu_off(rip)
            hashing = (o is not None and 0x1700 <= o <= 0x2300)
            if not hashing:
                consumers.append((rip, o, ctx.Rax, ctx.Rcx, ctx.Rdx))
                print(f"  DIGEST READ by consumer: {tag(rip, mods, xefu)}  rax={ctx.Rax:#x} rcx={ctx.Rcx:#x} rdx={ctx.Rdx:#x}")
                if len(consumers) >= 6:
                    break
            ctx.Dr7 = 0x1 | (0b11 << 16) | (0b11 << 18)
            ctx.ContextFlags = CTX_DR
            k32.SetThreadContext(hct, C.c_void_p(caddr))
            k32.ContinueDebugEvent(pid, mytid, DBG_CONTINUE)

    out = open("verify_emu.bin", "wb")
    def put(a, before, length):
        dump = E.rpm(h, a - before, length) or b""
        out.write(a.to_bytes(8,"little") + emu_base.to_bytes(8,"little") + before.to_bytes(4,"little") + len(dump).to_bytes(4,"little") + dump)
    for rip, o, *_ in consumers:
        put(rip, 0x80, 0x180)
    # always dump the SHA driver (0x8080c) and the verify (0x764b3) in full for manual RE
    put(emu_base + 0x80000, 0, 0xc00)   # driver function region
    put(emu_base + 0x76200, 0, 0x700)   # verify function region
    out.close()
    print(f"\nEmu.exe base={emu_base:#x}; dumped {len(consumers)} consumers + driver/verify to verify_emu.bin")

    k32.DebugActiveProcessStop(pid)
    print("detached; game should continue booting.")

if __name__ == "__main__":
    main()
