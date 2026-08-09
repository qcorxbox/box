import sys, re

def extract_strings(path, minlen=6):
    data = open(path, 'rb').read()
    out = []
    # ASCII
    for m in re.finditer(rb'[\x20-\x7e]{%d,}' % minlen, data):
        out.append(('A', m.group().decode('ascii')))
    # UTF-16LE
    for m in re.finditer(rb'(?:[\x20-\x7e]\x00){%d,}' % minlen, data):
        try:
            s = m.group().decode('utf-16-le')
            out.append(('U', s))
        except Exception:
            pass
    return out

path = sys.argv[1]
hits = extract_strings(path)
print(f"=== {path} : {len(hits)} strings (minlen>=6) ===")
# Show ones that look like protocol markers: pipe, url, http, dll name, export-ish, QBox, Matrix, Native, install
kw = re.compile(r'(pipe|\\\\\\\\\.\\\\|qbox|matrix|native|install|http|://|\.dll|hwid|spoof|geetest|sauth|cookie|loadlibrary|dllmain|version|product|company|description)', re.I)
seen = set()
for kind, s in hits:
    if kw.search(s):
        key = s.lower()
        if key in seen:
            continue
        seen.add(key)
        print(f"[{kind}] {s}")
