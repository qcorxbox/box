import subprocess, re, os, time, sys

dotnet = r"C:\Users\ASUS\.workbuddy\dn10\dotnet.exe"
cwd = r"E:\托盒"
args = [dotnet, "build", "Fantnel/Fantnel.csproj", "-c", "Release",
        "--disable-build-servers", "-p:DebugType=none", "-p:DebugSymbols=false"]

for i in range(1, 16):
    print(f"=== attempt {i} ===", flush=True)
    p = subprocess.run(args, cwd=cwd, capture_output=True, text=True)
    out = p.stdout + p.stderr
    if "Build succeeded" in out or "生成成功" in out:
        print("BUILD SUCCEEDED on attempt", i, flush=True)
        for line in out.splitlines():
            if "Build succeeded" in line or "生成成功" in line or "error" in line.lower():
                print(line, flush=True)
        sys.exit(0)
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
    print("locked files:", locked, flush=True)
    did = False
    for f in locked:
        try:
            if os.path.exists(f):
                os.remove(f)
                print("deleted", f, flush=True)
                did = True
        except Exception as e:
            print("del fail", f, repr(e), flush=True)
    if not did:
        print("no lockable file found; printing tail of errors:", flush=True)
        for line in out.splitlines()[-15:]:
            print(line, flush=True)
        time.sleep(2)
        # nothing to delete; still retry a couple times in case transient
    time.sleep(1)

print("GAVE UP after 15 attempts", flush=True)
sys.exit(1)
