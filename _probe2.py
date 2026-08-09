import zipfile, os
base = r"E:\托盒\Fantnel\bin\Release\net10.0\.game_cache\Game\Runtime\4661334467366178884-深邃的陷阱箱76\.minecraft"
jar = os.path.join(base, "mods", "4689645918625526379@2@8.jar")
print("size:", os.path.getsize(jar), "bytes")
z = zipfile.ZipFile(jar); n = z.namelist()
print("entries:", len(n))
for k in ["jna", "MaxHook", ".dll", "netty", "protocol", "heypixel"]:
    hit = [x for x in n if k.lower() in x.lower()]
    print(f"  {k:10s} -> {len(hit)}", hit[:3])
for meta in ["META-INF/mods.toml", "META-INF/MANIFEST.MF"]:
    if meta in n:
        print("---", meta, "---")
        print(z.read(meta).decode("utf-8", "ignore")[:500])
mh = os.path.join(base, "native", "MaxHook.dll")
print("\nMaxHook.dll size:", os.path.getsize(mh) if os.path.exists(mh) else "N/A")
