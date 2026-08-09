import os, ctypes, time

kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
dll_path = r"E:\托盒\MatrixNative\QBoxHook.dll"

local = os.environ.get("LOCALAPPDATA", "")
log_path = os.path.join(local, "QBoxHook.log")
if os.path.exists(log_path):
    try: os.remove(log_path)
    except Exception as e: print("del log warn:", e)

boot = r"E:\托盒\MatrixNative\boot_dbg.log"
if os.path.exists(boot):
    try: os.remove(boot)
    except Exception: pass

h = kernel32.LoadLibraryW(ctypes.c_wchar_p(dll_path))
err = ctypes.get_last_error()
print("LoadLibraryW handle =", h, " lastError =", err)

time.sleep(0.15)
print("===== boot_dbg.log IMMEDIATELY AFTER LOAD =====")
if os.path.exists(boot):
    with open(boot, "rb") as f:
        d = f.read()
    try:
        print(repr(d.decode("utf-16-le")))
    except Exception:
        print(repr(d))
else:
    print("(absent)")

# now connect pipe and send
time.sleep(0.3)
PIPE = r"\\.\pipe\QBoxMatrix"
hpipe = kernel32.CreateFileW(ctypes.c_wchar_p(PIPE), 0x40000000, 0, None, 3, 0, None)
cerr = ctypes.get_last_error()
print("CreateFile(pipe) =", hpipe, " lastError =", cerr)
if hpipe not in (0, -1):
    msg = b'{"action":"chat","text":"hello from qbox"}'
    wr = ctypes.c_uint32(0)
    ok = kernel32.WriteFile(hpipe, msg, len(msg), ctypes.byref(wr), None)
    print("WriteFile ok =", ok, " bytes =", wr.value)
    kernel32.CloseHandle(hpipe)
    time.sleep(0.3)

print("===== boot_dbg.log AFTER PIPE =====")
if os.path.exists(boot):
    with open(boot, "rb") as f:
        d = f.read()
    try:
        print(repr(d.decode("utf-16-le")))
    except Exception:
        print(repr(d))
else:
    print("(absent)")

print("===== QBoxHook.log =====")
if os.path.exists(log_path):
    with open(log_path, "rb") as f:
        data = f.read()
    try:
        txt = data.decode("utf-16-le")
    except Exception:
        txt = data.decode("utf-8", "replace")
    print("size=", len(data), repr(txt))
else:
    print("(no log)")
