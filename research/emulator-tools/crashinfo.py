"""Reproduce the Test-I crash under the debugger and capture the faulting instruction.

Preconditions (caller sets up): spin-wait in xefu file (parks boot); digest gate already bypassed
(xefu file 0x34b5c=EB); the package default.xbe signature byte flipped (invalid header). This script
attaches at the park, bypasses the header gate (xefu 0x362bd 0x75->0xEB) IN MEMORY, releases, and
catches the first-chance ACCESS_VIOLATION, reporting RIP, fault address, registers and disassembly.
"""
import os
import sys, ctypes as C
from ctypes import wintypes as W
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import emudbg as E, emutrace as T
import capstone

k32 = E.k32
EXC_BP = 0x80000003; EXC_SS = 0x80000004; EXC_AV = 0xC0000005
DBG_CONTINUE = 0x00010002; DBG_NOT = 0x80010001
SPIN_RVA = 0x362b6; HDR_RVA = 0x362bd
ORIG5 = bytes.fromhex("e9e9eeffff")

def main():
    pids = E.find_pids("Emu.exe")
    if not pids: print("not running"); return
    pid = pids[0]
    h = k32.OpenProcess(0x0400|0x0010|0x0020|0x0008, False, pid)
    mods = T.modinfo(h)
    xefu = [b for b,s,p in mods if "xefu_69c41281" in p.lower()][0]
    def modtag(a):
        for b,s,p in mods:
            if b<=a<b+s: return f"{p.rsplit(chr(92),1)[-1][:20]}+{a-b:#x}"
        return f"{a:#x}"
    spin = xefu+SPIN_RVA; hdr = xefu+HDR_RVA
    got=C.c_size_t()
    if E.rpm(h, spin, 2) != b"\xeb\xfe": print("not parked"); return
    if not k32.DebugActiveProcess(pid): print("attach fail",C.get_last_error()); return
    k32.DebugSetProcessKillOnExit(False)
    buf=(C.c_ubyte*192)()
    for _ in range(500):
        if not k32.WaitForDebugEvent(buf,200): break
        code=int.from_bytes(bytes(buf[0:4]),"little"); t=int.from_bytes(bytes(buf[8:12]),"little")
        k32.ContinueDebugEvent(pid,t,DBG_CONTINUE if code!=1 else DBG_NOT)
    # break in at spin
    k32.WriteProcessMemory(h,C.c_void_p(spin),(C.c_ubyte*1)(0xCC),1,C.byref(got)); k32.FlushInstructionCache(h,C.c_void_p(spin),1)
    tid=None
    for _ in range(3000):
        if not k32.WaitForDebugEvent(buf,4000): print("no spin bp"); k32.DebugActiveProcessStop(pid); return
        code=int.from_bytes(bytes(buf[0:4]),"little"); t=int.from_bytes(bytes(buf[8:12]),"little")
        if code==1:
            ec=int.from_bytes(bytes(buf[16:20]),"little"); ea=int.from_bytes(bytes(buf[32:40]),"little")
            if ec==EXC_BP and ea==spin: tid=t; break
            k32.ContinueDebugEvent(pid,t,DBG_NOT); continue
        k32.ContinueDebugEvent(pid,t,DBG_CONTINUE)
    print(f"parked/broke in tid {tid}")
    # restore spin jmp; bypass header gate in memory (0x75->0xEB); set Rip; continue
    k32.WriteProcessMemory(h,C.c_void_p(spin),(C.c_ubyte*5).from_buffer_copy(ORIG5),5,C.byref(got)); k32.FlushInstructionCache(h,C.c_void_p(spin),5)
    k32.WriteProcessMemory(h,C.c_void_p(hdr),(C.c_ubyte*1)(0xEB),1,C.byref(got)); k32.FlushInstructionCache(h,C.c_void_p(hdr),1)
    ht=k32.OpenThread(0x0002|0x0008|0x0010|0x0040,False,tid)
    ctx,caddr,_=T.make_ctx(); ctx.ContextFlags=0x00100013
    k32.GetThreadContext(ht,C.c_void_p(caddr)); ctx.Rip=spin; ctx.EFlags&=~0x100
    ctx.ContextFlags=0x00100013; k32.SetThreadContext(ht,C.c_void_p(caddr))
    k32.ContinueDebugEvent(pid,tid,DBG_CONTINUE)
    # catch the access violation
    md=capstone.Cs(capstone.CS_ARCH_X86,capstone.CS_MODE_64)
    for _ in range(50):
        if not k32.WaitForDebugEvent(buf,15000): print("no AV (timeout) — maybe it booted!"); break
        code=int.from_bytes(bytes(buf[0:4]),"little"); t=int.from_bytes(bytes(buf[8:12]),"little")
        if code!=1: k32.ContinueDebugEvent(pid,t,DBG_CONTINUE); continue
        ec=int.from_bytes(bytes(buf[16:20]),"little"); ea=int.from_bytes(bytes(buf[32:40]),"little")
        npar=int.from_bytes(bytes(buf[40:44]),"little")
        p0=int.from_bytes(bytes(buf[48:56]),"little"); p1=int.from_bytes(bytes(buf[56:64]),"little")
        if ec==EXC_AV:
            hct=k32.OpenThread(0x0008|0x0010|0x0040,False,t)
            ctx.ContextFlags=0x00100013; k32.GetThreadContext(hct,C.c_void_p(caddr))
            print(f"\n*** ACCESS VIOLATION at {modtag(ea)}  ({'write' if p0==1 else 'read'} fault addr {p1:#x})")
            print(f"  RIP={ctx.Rip:#x} ({modtag(ctx.Rip)})")
            print(f"  rax={ctx.Rax:#x} rbx={ctx.Rbx:#x} rcx={ctx.Rcx:#x} rdx={ctx.Rdx:#x}")
            print(f"  rsi={ctx.Rsi:#x} rdi={ctx.Rdi:#x} rbp={ctx.Rbp:#x} r15={ctx.R15:#x}")
            codeb=E.rpm(h, ctx.Rip-0x30, 0x60) or b""
            print("  disasm around RIP:")
            for ins in md.disasm(codeb, ctx.Rip-0x30):
                mk=" <== FAULT" if ins.address==ctx.Rip else ""
                print(f"    {modtag(ins.address)}: {ins.mnemonic:7} {ins.op_str}{mk}")
            k32.ContinueDebugEvent(pid,t,DBG_NOT); break
        k32.ContinueDebugEvent(pid,t,DBG_NOT if ec not in (EXC_BP,EXC_SS) else DBG_CONTINUE)
    k32.DebugActiveProcessStop(pid)
    print("detached.")

if __name__=="__main__": main()
