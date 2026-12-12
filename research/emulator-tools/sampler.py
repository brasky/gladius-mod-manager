"""Sample where Gladius's code actually executes: enumerate Emu.exe threads, suspend each briefly,
read RIP, bucket by module (or 'JIT/dynamic' if unmapped to an image). Tells us whether game code
runs from xefu (patchable on disk), the xeo3 kernel, or a dynamic JIT buffer."""
import os
import sys, time, ctypes as C
from ctypes import wintypes as W
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import emudbg as E, emutrace as T
k = E.k32

TH32CS_SNAPTHREAD = 0x00000004
class THREADENTRY32(C.Structure):
    _fields_=[("dwSize",W.DWORD),("cntUsage",W.DWORD),("th32ThreadID",W.DWORD),
              ("th32OwnerProcessID",W.DWORD),("tpBasePri",C.c_long),("tpDeltaPri",C.c_long),("dwFlags",W.DWORD)]

def thread_ids(pid):
    snap=k.CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD,0)
    te=THREADENTRY32(); te.dwSize=C.sizeof(te); out=[]
    if k.Thread32First(snap,C.byref(te)):
        while True:
            if te.th32OwnerProcessID==pid: out.append(te.th32ThreadID)
            if not k.Thread32Next(snap,C.byref(te)): break
    k.CloseHandle(snap); return out

def main():
    pid=E.find_pids("Emu.exe")
    if not pid: print("Emu not running"); return
    pid=pid[0]
    h=k.OpenProcess(0x0400|0x0010,False,pid)
    mods=T.modinfo(h)
    def tag(a):
        best=None
        for b,s,p in mods:
            if b<=a<b+s: return p.rsplit("\\",1)[-1]
        return "<JIT/dynamic/unmapped>"
    from collections import Counter
    hits=Counter(); samples=0
    ctx,caddr,_=T.make_ctx()
    for rnd in range(40):
        for tid in thread_ids(pid):
            ht=k.OpenThread(0x0002|0x0008|0x0010,False,tid)  # SUSPEND|GET_CONTEXT|SET? use 0x0002 SUSPEND_RESUME,0x0008 GET,0x0010 SET
            if not ht: continue
            if k.SuspendThread(ht)!=0xFFFFFFFF:
                ctx.ContextFlags=0x00100001  # CONTEXT_CONTROL
                if k.GetThreadContext(ht,C.c_void_p(caddr)):
                    hits[tag(ctx.Rip)]+=1; samples+=1
                k.ResumeThread(ht)
            k.CloseHandle(ht)
        time.sleep(0.05)
    print(f"sampled {samples} thread-RIPs over ~2s:")
    for name,n in hits.most_common():
        print(f"  {n:5}  {name}")
    k.CloseHandle(h)

if __name__=="__main__": main()
