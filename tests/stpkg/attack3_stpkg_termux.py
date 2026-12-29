"""Third round against stpkg-termux: updates that change links, links in circles, several stpkg at once.
usage: attack3_stpkg_termux.py <checkout>   temp folders only, repository on 127.0.0.1"""
import sys, os, random, re, json, collections, subprocess, concurrent.futures as cf
CO = os.path.abspath(sys.argv[1])
src = open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "attack_stpkg_termux.py")).read()
exec(compile(src.split("\nwith Box() as b:   # control")[0], "attack1", "exec"))
APPFILES = {"bin/node": APP, "home/.bashrc": "user file"}
def entries(r):
    names = ["a", "b", "c", "bin", "lib"]; rel = lambda n: "/".join(r.choice(names) for _ in range(n)); seen, ent = set(), []
    for _ in range(r.randint(1, 5)):
        p = rel(r.randint(1, 4)) + r.choice(["", "/node", "/.bashrc"])
        if p in seen: continue
        seen.add(p); t = r.choice([lambda: "/".join([".."] * r.randint(1, 5) + [r.choice(names + ["home"])]), lambda: rel(r.randint(1, 3)), lambda: rel(1) + "/.." * r.randint(1, 4) + "/" + r.choice(["bin", "home"]), lambda: "/data/data/com.termux/files/usr/" + rel(2), lambda: "."])()
        ent.append((p, *r.choice([("link", t), ("link", t), ("file", "EVIL"), ("exec", HELLO)])))
    return ent
def fuzz(seed):
    r = random.Random(10_000 + seed); bad = []; half = []; ok = 0; tot = 0
    with Box() as b:
        def look(when):
            for f, v in b.outside().items():
                if f in APPFILES:
                    if v != APPFILES[f]: bad.append(f"seed {seed} {when}: CHANGED {f}")
                elif not (f.startswith("bin/") and "# stpkg-termux launcher for " in v): bad.append(f"seed {seed} {when}: NEW OUTSIDE {f}")
            for f in APPFILES:
                if b.rd(f).startswith("<"): bad.append(f"seed {seed} {when}: DELETED {f}")
        for ver in range(1, 4):
            for p in ("p0", "p1", "p2"): b.repo.add(p, entries(r), version=f"{ver}.0")
            for p in r.sample(["p0", "p1", "p2"], 3):
                tot += 1
                try: rc = b.run("termux", p)
                except subprocess.TimeoutExpired: bad.append(f"seed {seed}: HANGS on install {p}"); continue
                ok += rc == 0; look(f"v{ver} {p}")
                if rc and "Nothing was changed" not in b.out and "taken off PATH" not in b.out: half.append(f"seed {seed}: refused, but not 'Nothing was changed': {tail(b)}")
                if r.random() < .3: b.run("remove", p); look(f"remove {p}")
        for p in ("p0", "p1", "p2"):
            if b.run("remove", p) and "is not installed" not in b.out: bad.append(f"seed {seed}: REMOVE FAILS: {tail(b)}")
            look("end " + p)
        left = [f for d, _, fs in os.walk(b.p + "/opt/termux") for f in fs]
        if left: bad.append(f"seed {seed}: LEFT BEHIND")
    return tot, ok, bad, half
with cf.ThreadPoolExecutor(4) as ex: res = list(ex.map(fuzz, range(160)))
def group(xs):
    key = lambda x: re.sub(r"links in a circle at \S+", "links in a circle", re.sub(r"/\S+|'[^']*'", "..", x.split(": ", 1)[1]))[:80]; n = collections.Counter(map(key, xs)); first = {}
    for x in xs: first.setdefault(key(x), x[:240])
    return "\n".join(f"{c}x  e.g. {first[k]}" for k, c in n.most_common())
bads = [x for q in res for x in q[2]]; halves = [x for q in res for x in q[3]]
report(f"10a random updates: 160 seeds, {sum(q[0] for q in res)} installs, {sum(q[1] for q in res)} accepted: outside untouched, no hang, remove works, nothing left", bool(bads), group(bads) or "all four hold")
report("10b a refused update stops half way (remove cleans up, see 10a)", bool(halves), group(halves) or "every refusal came before the first move")
with Box() as b:
    b.repo.add("ring", [("x", "link", "y"), ("y", "link", "x"), ("x/f", "file", "1")]); rc = b.run("termux", "ring"); report("11 links in a circle", rc == 0 or "Nothing was changed" not in b.out and "circle" not in b.out, f"rc={rc}; {tail(b)}")
HOOK = """const fs=require('node:fs'),w=fs.writeFileSync,rm=fs.rmSync,A=fs.appendFileSync;let mine=false;const L=(t)=>{const f=fs.openSync(process.env.OVL,'a');fs.writeSync(f,`${process.hrtime.bigint()} ${process.pid} ${t}\\n`);fs.closeSync(f)};
fs.writeFileSync=function(p,...a){const lock=String(p).endsWith('/opt/termux/lock');const r=w.call(this,p,...a);if(lock){mine=true;L('in')}return r};
fs.rmSync=function(p,...a){if(String(p).endsWith('/opt/termux/lock')&&mine){L('out');mine=false}return rm.call(this,p,...a)};"""
def race(stale):
    with Box() as b:
        b.repo.add("good", [("bin/good", "exec", HELLO)]); os.makedirs(b.p + "/opt/termux"); h = b.w + "/web/h.js"; open(h, "w").write(HOOK); log = b.w + "/web/o.txt"; open(log, "w").close()
        if stale: open(b.p + "/opt/termux/lock", "w").write("99999999 5\n")
        e = dict(os.environ, OVL=log, STPKG_PREFIX=b.p, TMPDIR=b.p + "/tmp", STPKG_TERMUX_REPO=f"http://127.0.0.1:{b.srv.server_port}", STPKG_PYTHON=sys.executable, STPKG_SH="/bin/sh")
        ps = [subprocess.Popen(["node", "-r", h, CO + "/phone-home/stpkg.js", "termux", "good"], env=e, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) for _ in range(6)]
        for p in ps: p.wait(60)
        inside, over = set(), False
        for _, pid, what in sorted((l.split() for l in open(log)), key=lambda x: int(x[0])):
            if what == "in": inside.add(pid); over |= len(inside) > 1
            else: inside.discard(pid)
        return over
for stale in (False, True):
    n = sum(race(stale) for _ in range(40)); report(f"12 six stpkg at once, {'an old lock is lying there' if stale else 'no lock yet'}: two inside at the same time", n > 0, f"in {n} of 40 rounds")
print(f"RECORD: checks={len(rows)} broken={sum(rows)}"); sys.exit(1 if any(rows) else 0)
