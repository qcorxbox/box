import zipfile
p = r"E:/托盒/Fantnel/bin/Release/net10.0/.game_cache/GameMods/4661334467366178884/4681704866889354274@3@0.jar"
z = zipfile.ZipFile(p)
n = z.namelist()
print("entries:", len(n))
hit = [x for x in n if "netease" in x.lower()]
print("netease entries:", len(hit))
for x in hit[:20]:
    print("  ", x)
for meta in ["META-INF/mods.toml", "fabric.mod.json", "mcmod.info", "META-INF/MANIFEST.MF"]:
    if meta in n:
        print("---", meta, "---")
        print(z.read(meta).decode("utf-8", "ignore")[:900])
