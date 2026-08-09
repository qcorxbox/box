import re
p = r"E:\托盒\Fantnel\bin\Release\net10.0\.game_cache\Game\Runtime\4661334467366178884-深邃的陷阱箱76\.minecraft\logs\latest.log"
lines = open(p, encoding="utf-8", errors="ignore").read().splitlines()
keys = ["Duplicate handler name", "Connecting to", "Setting user", "Started 2 worker threads",
        "Error executing task", "Stopping worker threads", "Loaded", "disconnect", "Disconnect"]
out = []
for l in lines:
    m = re.match(r"\[(\d+)月(\d+) ([\d:.]+)\]", l) or re.match(r"\[\d+(\d月\d+) ([\d:.]+)\]", l)
    ts = re.search(r"(\d\d:\d\d:\d\d\.\d+)", l[:40])
    if not ts:
        continue
    for k in keys:
        if k in l:
            tag = l.split("]")[-2].split("[")[-1] if "]" in l else ""
            out.append((ts.group(1), k, l[l.find("]", 30)+1:][:110].strip()))
            break
for t, k, rest in out[-28:]:
    print(f"{t}  {k:26s} | {rest[:80]}")
