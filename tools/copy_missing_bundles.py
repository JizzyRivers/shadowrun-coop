# Additively copies asset bundles missing from Hong Kong's StreamingAssets/standalone out of the Dragonfall and Returns installs.
# Never overwrites. Writes standalone_added.txt (one relative path per line) so it can be undone with --undo.
import os, shutil, sys
hk = r"D:\Games\Shadowrun Hong Kong\Shadowrun Hong Kong\SRHK_Data\StreamingAssets\standalone"
srcs = [r"D:\Games\Shadowrun Dragonfall\Dragonfall_Data\StreamingAssets\standalone",
        r"D:\Games\shadowrunReturns\Shadowrun_Data\StreamingAssets\standalone"]
manifest = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "standalone_added.txt")
def files(r): return {os.path.relpath(os.path.join(d, f), r): os.path.join(d, f) for d, _, fs in os.walk(r) for f in fs}
if "--undo" in sys.argv:
    for rel in open(manifest).read().splitlines():
        p = os.path.join(hk, rel)
        if os.path.exists(p): os.remove(p)
    print("removed files listed in", manifest); sys.exit()
have = {k.lower() for k in files(hk)}
added = []; failed = []
mf = open(manifest, "a")
for s in srcs:
    n = 0
    for rel, full in files(s).items():
        if rel.lower() in have: continue
        dst = os.path.join(hk, rel); os.makedirs(os.path.dirname(dst), exist_ok=True)
        try:
            shutil.copy2(full, dst)
        except Exception as e:
            failed.append((full, str(e)))
            if os.path.exists(dst): os.remove(dst)
            continue
        mf.write(rel + "\n"); mf.flush(); have.add(rel.lower()); added.append(rel); n += 1
    print("%-70s copied %d" % (s, n))
mf.close()
print("total added:", len(added), "-> manifest", os.path.abspath(manifest))
for f, e in failed: print("FAILED", f, e)
