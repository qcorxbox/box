import subprocess, re, os, sys, time

dotnet = r"C:\Users\ASUS\.workbuddy\dn10\dotnet.exe"
cwd = r"E:\托盒"
logpath = r"E:\托盒\build_log.txt"

def log(msg):
    with open(logpath, "a", encoding="utf-8") as f:
        f.write(msg + "\n")
    print(msg, flush=True)

log("=== build2 started " + time.strftime("%H:%M:%S") + " ===")

projects = [
    r"Nirvana.Common/Nirvana.Common.csproj",
    r"Nirvana.Public/Nirvana.Public.csproj",
    r"Fantnel/Fantnel.csproj",
]

# shared base args
base = [dotnet, "build", "-c", "Release", "--disable-build-servers",
        "-p:DebugType=none", "-p:DebugSymbols=false", "-m:1"]

for proj in projects:
    done = False
    for attempt in range(1, 21):
        log(f"[build {proj}] attempt {attempt}")
        args = base + [proj]
        p = subprocess.run(args, cwd=cwd, capture_output=True, text=True)
        out = p.stdout + p.stderr
        if "Build succeeded" in out or "生成成功" in out:
            log(f"[build {proj}] SUCCEEDED on attempt {attempt}")
            done = True
            break
        # collect locked files
        locked = set()
        for line in out.splitlines():
            if ("CS2012" in line or "MC1000" in line) and "E:\\托盒" in line:
                m = re.search(r'E:\\托盒[^“”]+', line)
                if m:
                    locked.add(m.group(0).rstrip('“”'))
            if "Access to the path" in line and "E:\\托盒" in line:
                m = re.search(r'E:\\托盒[^’' + "'" + r'"]+', line)
                if m:
                    locked.add(m.group(0).rstrip())
        log(f"[build {proj}] locked={locked}")
        did = False
        for f in locked:
            try:
                if os.path.exists(f):
                    os.remove(f)
                    log(f"  deleted {f}")
                    did = True
            except Exception as e:
                log(f"  del fail {f} {e!r}")
        if not did:
            # no lockable file; show tail
            for l in out.splitlines()[-12:]:
                log("  " + l)
        time.sleep(1)
    if not done:
        log(f"[build {proj}] GAVE UP")
        sys.exit(1)

log("=== ALL PROJECTS BUILT ===")
sys.exit(0)
