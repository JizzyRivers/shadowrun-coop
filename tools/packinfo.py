import sys, os, re, hashlib
roots = {"HK":r"D:\Games\Shadowrun Hong Kong\Shadowrun Hong Kong\SRHK_Data\StreamingAssets\ContentPacks",
         "DF":r"D:\Games\Shadowrun Dragonfall\Dragonfall_Data\StreamingAssets\ContentPacks",
         "SR":r"D:\Games\shadowrunReturns\Shadowrun_Data\StreamingAssets\ContentPacks"}
for k,r in roots.items():
    for p in sorted(os.listdir(r)):
        b = open(os.path.join(r,p,"project.cpack.bytes"),'rb').read()
        strs = re.findall(rb'[\x20-\x7e]{3,}', b)
        print(k, p, [s.decode() for s in strs])
print()
def tree(root):
    d = {}
    for dp,_,fs in os.walk(root):
        for f in fs:
            full = os.path.join(dp,f); d[os.path.relpath(full,root)] = os.path.getsize(full)
    return d
def cmp(a,b,label):
    A,B = tree(a),tree(b)
    both = set(A)&set(B); diff = [f for f in both if A[f]!=B[f]]
    print(label, "| A files",len(A),"B files",len(B),"| common",len(both),"| size-differs",len(diff),"| only A",len(set(A)-set(B)),"| only B",len(set(B)-set(A)))
cmp(os.path.join(roots["DF"],"shadowrun_core"), os.path.join(roots["HK"],"shadowrun_core"), "core DF vs HK")
cmp(os.path.join(roots["DF"],"shadowrun_core"), os.path.join(roots["SR"],"shadowrun_core"), "core DF vs SR")
cmp(os.path.join(roots["DF"],"seattle"), os.path.join(roots["SR"],"seattle"), "seattle DF vs SR")
cmp(os.path.join(roots["DF"],"dead_man_switch"), os.path.join(roots["SR"],"dead_man_switch"), "dms DF vs SR")
