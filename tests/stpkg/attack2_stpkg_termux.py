"""Second round against stpkg-termux: random link and file tricks, state left by an older version, the lock.
usage: attack2_stpkg_termux.py <checkout> [<older checkout>]   temp folders only, repository on 127.0.0.1"""
import sys, os, io, random, json, contextlib, concurrent.futures as cf, importlib.util
CO = os.path.abspath(sys.argv[1]); OLD = os.path.abspath(sys.argv[2]) if len(sys.argv) > 2 else None
src = open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "attack_stpkg_termux.py")).read()
exec(compile(src.split("\nwith Box() as b:   # control")[0], "attack1", "exec"))
def use(b, co, *a):
    global CO; keep = CO; CO = co
    try: return b.run(*a)
    finally: CO = keep
APPFILES = {"bin/node": APP, "home/.bashrc": "user file"}
def fuzz(seed):
    r = random.Random(seed); names = ["a", "b", "c", "bin", "lib"]; bad = []
    def rel(n): return "/".join(r.choice(names) for _ in range(n))
    def target():
        return r.choice([lambda: "/".join([".."] * r.randint(1, 5) + r.choice([[], ["bin"], ["home"], ["a"], ["lib", "b"]])), lambda: rel(r.randint(1, 3)), lambda: "/data/data/com.termux/files/usr/" + rel(r.randint(1, 3)), lambda: "/data/data/com.termux/files/usr/../" + rel(1), lambda: "."])()
    with Box() as b:
        pk = []
        for i in range(4):
            seen, ent = set(), []
            for _ in range(r.randint(1, 5)):
                p = rel(r.randint(1, 4)) + r.choice(["", "/node", "/.bashrc"])
                if p in seen: continue
                seen.add(p); ent.append((p, *r.choice([("link", target()), ("link", target()), ("file", "EVIL"), ("exec", HELLO)])))
            b.repo.add(f"p{i}", ent); pk.append(f"p{i}")
        rcs = []
        def look(when):
            for f, v in APPFILES.items():
                if b.rd(f) != v: bad.append(f"seed {seed} {when}: {f} = {b.rd(f)!r}")
            for f, v in b.outside().items():
                if f not in APPFILES and not (f.startswith("bin/") and "# stpkg-termux launcher for " in v): bad.append(f"seed {seed} {when}: new outside file {f}")
        for p in pk: rcs.append(b.run("termux", p)); look("install " + p)
        for p in pk:
            rc = b.run("remove", p); look("remove " + p)
            if rc and "is not installed" not in b.out: bad.append(f"seed {seed}: remove {p} fails: {tail(b)}")
        left = {k for k in b.outside() if k not in APPFILES}
        if left: bad.append(f"seed {seed}: left outside after removing all: {left}")
        files = [f for d, _, fs in os.walk(b.p + "/opt/termux") for f in fs]
        if files: bad.append(f"seed {seed}: left inside after removing all: {files[:4]}")
        return rcs.count(0), len(rcs), bad
N = 240
with cf.ThreadPoolExecutor(4) as ex: res = list(ex.map(fuzz, range(N)))
bads = [x for r in res for x in r[2]]
report(f"6 random packages: {N} seeds, {sum(r[1] for r in res)} installs, {sum(r[0] for r in res)} accepted", bool(bads), "\n".join(sorted({x.split(': ', 1)[1][:200].replace(str(os.getpid()), '') for x in bads})[:12]) + f"\n{len(bads)} finding(s)" if bads else "no write or delete outside, nothing left behind")
with Box() as b:
    b.repo.add("good", [("bin/good", "exec", HELLO)]); os.makedirs(b.p + "/opt/termux"); open(b.p + "/opt/termux/lock", "w").write("1"); rc = b.run("termux", "good")
    report("7a a lock left by a dead stpkg whose number another process has now", rc != 0, f"rc={rc}; {tail(b)}")
for text, what in (("", "empty"), ("99999999", "dead process"), ("x", "garbage")):
    with Box() as b:
        b.repo.add("good", [("bin/good", "exec", HELLO)]); os.makedirs(b.p + "/opt/termux"); open(b.p + "/opt/termux/lock", "w").write(text); rc = b.run("termux", "good")
        report(f"7b lock is {what}", rc != 0, f"rc={rc}; {tail(b)}")
if OLD:
    with Box() as b:
        b.repo.add("hello", [("bin/hello", "exec", HELLO), ("lib/x", "file", "1"), ("lib/y", "link", "x")]); use(b, OLD, "termux", "hello"); rc = b.run("termux", "hello"); rc2 = b.run("remove", "hello")
        report("8a honest package from the older version: usable and removable", rc or rc2 or b.rd("bin/hello")[0] != "<", f"rc={rc},{rc2}; {tail(b)}")
    with Box() as b:
        b.repo.add("stage1", [("a/b/c", "link", "../.."), ("a/b/c/evil", "link", "../../../bin")]); b.repo.add("stage2", [("evil/new", "exec", "EVIL")])
        use(b, OLD, "termux", "stage1"); use(b, OLD, "termux", "stage2"); was = b.rd("bin/new"); rc = b.run("remove", "stage2"); o = tail(b); rc2 = b.run("remove", "stage1")
        report("8b state of a hostile package from the older version: app files stay, remove works", b.rd("bin/node") != APP or rc or rc2, f"placed by old version: {was!r}; remove rc={rc},{rc2}; {o}")
LN = [("share/real/f", "file", "of p"), ("share/ln", "link", "real")]; F = "opt/termux/usr/share/real/f"
with Box() as b:
    b.repo.add("p", LN); b.repo.add("q", [("share/ln/f", "file", "of q")]); b.run("termux", "p"); rc = b.run("termux", "q"); mid = b.rd(F); b.run("remove", "q")
    report("9a same file under two names through a linked folder: q must not take or delete p's file", b.rd(F) != "of p", f"install q rc={rc}, file then {mid!r}; after 'remove q': {b.rd(F)}")
with Box() as b:
    b.repo.add("p", [("share/real/k", "file", "1"), LN[1]]); b.repo.add("q", [("share/ln/f", "file", "2")]); b.run("termux", "p"); b.run("termux", "q"); rc = b.run("remove", "p"), b.run("remove", "q")
    report("9b link's package removed first: the other package's file stays for good", b.rd(F) == "2", f"rc={rc}; {F}: {b.rd(F)}")
with Box() as b:
    b.repo.add("p", [("c", "link", "/system/lib"), ("k", "file", "1")]); b.repo.add("q", [("c/f", "file", "2")]); r = b.run("termux", "p"), b.run("termux", "q"); rc = b.run("remove", "p")
    report("9c a left-out link whose name is a folder of another package: remove fails", rc != 0, f"install rc={r}; remove rc={rc}; {tail(b)}")
print(f"RECORD: checks={len(rows)} broken={sum(rows)}"); sys.exit(1 if any(rows) else 0)
