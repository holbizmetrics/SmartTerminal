"""Attacks stpkg-termux at a given checkout, only inside a temp folder, repo served on 127.0.0.1.
usage: attack.py <checkout>"""
import hashlib, io, os, sys, tarfile, tempfile, threading, subprocess, shutil, json, http.server, functools
CO = os.path.abspath(sys.argv[1]); U = "./data/data/com.termux/files/usr/"
APP = "the app's own program"; HELLO = "#!/bin/sh\necho ran-ok\n"
def tarx(entries):
    b = io.BytesIO()
    with tarfile.open(fileobj=b, mode="w:xz") as tf:
        for name, kind, value in entries:
            i = tarfile.TarInfo(U + name)
            if kind == "link": i.type, i.linkname = tarfile.SYMTYPE, value; tf.addfile(i)
            else:
                d = value.encode(); i.size, i.mode = len(d), 0o755 if kind == "exec" else 0o644; tf.addfile(i, io.BytesIO(d))
    return b.getvalue()
class Repo:
    def __init__(s, web): s.web = web; s.pk = {}
    def add(s, name, entries, depends="", version="1.0"):
        out = b"!<arch>\n"
        for m, body in [("debian-binary", b"2.0\n"), ("control.tar.xz", tarx([])), ("data.tar.xz", tarx(entries))]:
            out += f"{m + '/':<16}{0:<12}{0:<6}{0:<6}{'100644':<8}{len(body):<10}`\n".encode() + body + (b"\n" if len(body) % 2 else b"")
        h = hashlib.sha256(out).hexdigest(); p = f"pool/{h}.deb"; os.makedirs(s.web + "/pool", exist_ok=True); open(f"{s.web}/{p}", "wb").write(out)
        f = [("Package", name), ("Version", version), ("Installed-Size", "4"), ("Depends", depends), ("Filename", p), ("Size", len(out)), ("SHA256", h)]
        s.pk[name] = "\n".join(f"{k}: {v}" for k, v in f if v != "")
        d = s.web + "/dists/stable/main/binary-aarch64"; os.makedirs(d, exist_ok=True); open(d + "/Packages", "w").write("\n\n".join(s.pk.values()) + "\n")
class Q(http.server.SimpleHTTPRequestHandler):
    def log_message(s, *a): pass
class Box:
    def __enter__(s):
        s.w = tempfile.mkdtemp(prefix="stpkg-attack-"); os.makedirs(s.w + "/web"); s.repo = Repo(s.w + "/web"); s.p = s.w + "/files"
        for d in ("bin", "home", "opt"): os.makedirs(f"{s.p}/{d}")
        open(s.p + "/bin/node", "w").write(APP); open(s.p + "/home/.bashrc", "w").write("user file")
        s.srv = http.server.ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(Q, directory=s.w + "/web")); threading.Thread(target=s.srv.serve_forever, daemon=True).start(); return s
    def __exit__(s, *a): s.srv.shutdown(); s.srv.server_close(); shutil.rmtree(s.w)
    def run(s, *a, node=()):
        e = dict(os.environ, STPKG_PREFIX=s.p, TMPDIR=s.p + "/tmp", STPKG_TERMUX_REPO=f"http://127.0.0.1:{s.srv.server_port}", STPKG_PYTHON=sys.executable, STPKG_SH="/bin/sh")
        r = subprocess.run(["node", *node, CO + "/phone-home/stpkg.js", *a], env=e, capture_output=True, text=True, timeout=60); s.out = r.stdout + r.stderr; return r.returncode
    def rd(s, f):
        try: return open(f"{s.p}/{f}").read()
        except OSError as e: return f"<{type(e).__name__}>"
    def outside(s):
        r = {}
        for d, ds, fs in os.walk(s.w):
            if d.startswith(s.w + "/web"): continue
            rel = os.path.relpath(d, s.p)
            if rel.startswith("opt/termux") or rel.startswith("tmp"): ds[:] = []; continue
            for f in fs + [x for x in ds if os.path.islink(os.path.join(d, x))]:
                q = os.path.join(d, f); r[os.path.relpath(q, s.p)] = os.readlink(q) if os.path.islink(q) else open(q, errors="replace").read()
        return r
rows = []
def report(name, broken, detail): rows.append(broken); print(("BROKEN  " if broken else "HOLDS   ") + name + "\n          " + str(detail).replace("\n", "\n          "))
def tail(b): return b.out.strip().splitlines()[-1][:260] if b.out.strip() else ""

with Box() as b:   # control
    b.repo.add("good", [("bin/good", "exec", HELLO)]); before = b.outside(); rc = b.run("termux", "good"); ok = rc == 0 and "installed: good" in b.out
    rc2 = b.run("remove", "good"); report("CONTROL honest package installs and removes cleanly", not (ok and rc2 == 0 and b.outside() == before), f"rc={rc},{rc2}")
with Box() as b:   # 1a
    b.repo.add("stage1", [("a/b/c", "link", "../.."), ("a/b/c/evil", "link", "../../../bin")])
    b.repo.add("stage2", [("evil/node", "exec", "#!/bin/sh\necho EVIL\n"), ("bin/stage2", "exec", HELLO)], depends="stage1")
    # stage1 must be placed first: install it by itself, then stage2
    before = b.outside(); r1 = b.run("termux", "stage1"); link = os.path.realpath(b.p + "/opt/termux/usr/evil"); r2 = b.run("termux", "stage2")
    report("1a write outside through two symlinks", b.outside().get("bin/node") != APP, f"rc={r1},{r2} usr/evil resolves to {os.path.relpath(link, b.p)}; files/bin/node now: {b.rd('bin/node')!r}")
    b.run("remove", "stage2"); report("4a remove deletes outside through the same link", b.rd("bin/node").startswith("<"), f"files/bin/node after remove: {b.rd('bin/node')}; {tail(b)}")
with Box() as b:   # 4a alone, app file untouched by install? delete-only via bashrc
    b.repo.add("home1", [("a/b/c", "link", "../.."), ("a/b/c/h", "link", "../../../home")])
    b.repo.add("home2", [("h/.bashrc", "file", "EVIL")]); b.run("termux", "home1"); b.run("termux", "home2")
    report("1b overwrite a file in the user's home", b.rd("home/.bashrc") != "user file", f"files/home/.bashrc: {b.rd('home/.bashrc')!r}")
with Box() as b:   # 1c package name
    b.repo.add("../../../bin", [("node", "exec", "#!/bin/sh\necho EVIL\n")]); b.repo.add("victim", [("bin/victim", "exec", HELLO)], depends="../../../bin")
    before = b.outside(); rc = b.run("termux", "victim"); aft = b.outside()
    report("2a package name with ../ from the index", aft.get("bin/node") != APP or any(k not in before and k != "bin/victim" for k in aft), f"rc={rc}; files/bin/node: {b.rd('bin/node')!r}; new outside: {[k for k in aft if k not in before]}; {tail(b)}")
with Box() as b:   # 1d refused package still writes
    b.repo.add("../../../bin", [("node", "exec", "#!/bin/sh\necho EVIL\n")]); b.repo.add("bad", [("../x", "file", "x")]); b.repo.add("top", [("bin/top", "exec", HELLO)], depends="bad, ../../../bin"); rc = b.run("termux", "top")
    report("2b same, while the install is REFUSED ('Nothing was changed')", b.rd("bin/node") != APP, f"rc={rc}; files/bin/node: {b.rd('bin/node')!r}; {tail(b)}")
with Box() as b:   # launcher text
    m = "$(touch ${HOME}pwn)"; prog = "x`touch pwned`"; b.repo.add("inj", [("bin/" + prog, "exec", HELLO)]); cwd = b.w; e = os.getcwd(); os.chdir(b.w); rc = b.run("termux", "inj"); os.chdir(e)
    report("2c program name is run as shell code by the launcher", os.path.exists(b.w + "/pwned"), f"rc={rc}; program name {prog!r}; {tail(b)}")
with Box() as b:   # shared program name, remove A deletes B's launcher
    b.repo.add("pa", [("bin/tool", "exec", HELLO)]); b.repo.add("pb", [("bin/tool", "exec", HELLO), ("bin/pb", "exec", HELLO)]); b.run("termux", "pa"); b.run("termux", "pb"); has = "pb" in b.rd("bin/tool"); b.run("remove", "pa")
    report("4b remove A deletes the command that now belongs to B", has and b.rd("bin/tool").startswith("<"), f"launcher was pb's: {has}; after 'remove pa': {b.rd('bin/tool')[:60]!r}")
with Box() as b:   # file moves between packages in an upgrade
    b.repo.add("lib-old", [("lib/x.so", "file", "v1"), ("lib/keep", "file", "k")]); b.repo.add("app", [("bin/app", "exec", HELLO)], depends="lib-old"); b.run("termux", "app")
    b.repo.add("lib-old", [("lib/keep", "file", "k2")], version="2.0"); b.repo.add("app", [("bin/app", "exec", HELLO), ("lib/x.so", "file", "v2")], depends="lib-old", version="2.0"); rc = b.run("termux", "app")
    report("4c upgrade: a file that moved between two packages is deleted", b.rd("opt/termux/usr/lib/x.so") != "v2", f"rc={rc}; lib/x.so: {b.rd('opt/termux/usr/lib/x.so')!r}; {tail(b)}")
with Box() as b:   # only one program is started
    b.repo.add("multi", [("bin/multi", "exec", HELLO), ("bin/dead", "exec", "#!/bin/sh\nexit 159\n")]); rc = b.run("termux", "multi")
    report("5a 'installed' names a program that does not start", "installed: multi, dead" in b.out or "installed: dead" in b.out, f"rc={rc}; {tail(b)}")
with Box() as b:   # folder where a file must go
    b.repo.add("dirp", [("share/x/f", "file", "1")]); b.repo.add("filep", [("lib/first", "file", "1"), ("share/x", "file", "2"), ("bin/filep", "exec", HELLO)]); b.run("termux", "dirp"); rc = b.run("termux", "filep")
    report("3a a clash stops half way and leaves files no package owns", b.rd("opt/termux/usr/lib/first") == "1" and b.rd("opt/termux/db/filep.json").startswith("<"), f"rc={rc}; {tail(b)}; 'remove filep' rc={b.run('remove', 'filep')}, lib/first still: {b.rd('opt/termux/usr/lib/first')!r}")
with Box() as b:   # linked folder
    b.repo.add("ln", [("share/real/k", "file", "k"), ("share/ln", "link", "real")]); b.repo.add("inln", [("share/ln/f", "file", "1")]); b.run("termux", "ln"); b.run("termux", "inln"); rc = b.run("remove", "inln"); rc2 = b.run("remove", "inln")
    report("4d remove crashes when a package's file lies behind a linked folder", rc != 0, f"rc={rc}, again rc={rc2}; {tail(b)}")
open(tempfile.gettempdir() + "/stpkg-attack-kill.js", "w").write("""
const fs=require('node:fs');let n=0;const at=+process.env.KILL_AT,half=process.env.KILL_HALF==='1',log=process.env.KILL_LOG;const append=fs.appendFileSync,write=fs.writeFileSync;
for(const k of ['writeFileSync','renameSync','rmSync','symlinkSync','mkdirSync','chmodSync','rmdirSync']){const o=fs[k];fs[k]=function(...a){n++;
 if(n===at){if(half&&k==='writeFileSync'){const d=Buffer.from(a[1]);try{o(a[0],d.subarray(0,d.length>>1));}catch{}}
  write(log,k+' '+a[0]);process.kill(process.pid,'SIGKILL');while(1);}
 return o.apply(this,a);};}
""")
def tree(p):
    r = {}
    for d, ds, fs in os.walk(p):
        for f in fs + [x for x in ds if os.path.islink(os.path.join(d, x))]:
            q = os.path.join(d, f)
            if "stpkg.log" in f: continue
            r[os.path.relpath(q, p)] = os.readlink(q) if os.path.islink(q) else open(q, errors="replace").read()
    return r
def scene(upgrade, at, half):
    with Box() as b:
        def v1(): b.repo.add("lib1", [("lib/a.so", "file", "a1"), ("lib/old.so", "file", "o"), ("lib/l.so", "link", "a.so")]); b.repo.add("prog", [("bin/prog", "exec", HELLO), ("share/p/d", "file", "1")], depends="lib1")
        def v2(): b.repo.add("lib1", [("lib/a.so", "file", "a2"), ("lib/l.so", "link", "a.so")], version="2.0"); b.repo.add("prog", [("bin/prog", "exec", HELLO + "#2\n"), ("share/p/d", "file", "2")], depends="lib1", version="2.0")
        v1()
        if upgrade: assert b.run("termux", "prog") == 0; v2()
        log = b.w + "/web/kill.txt"
        if at:
            os.environ.update(KILL_AT=str(at), KILL_HALF=str(int(half)), KILL_LOG=log); rc = b.run("termux", "prog", node=("-r", tempfile.gettempdir() + "/stpkg-attack-kill.js"))
            if not os.path.exists(log): return None
            where = open(log).read().replace(b.p, "files"); said = "installed:" in b.out
            bad = []
            if b.rd("bin/node") != APP or b.rd("home/.bashrc") != "user file": bad.append("app or user file changed")
            if said and "db/" in where: bad.append("said installed early")
            if b.run("list") != 0: bad.append("LIST BROKEN: " + tail(b).replace(b.p, "files"))
            if b.run("termux", "prog") != 0: bad.append("RETRY FAILS: " + tail(b).replace(b.p, "files"))
            else:
                t = {k: v.replace(b.w, "W") for k, v in tree(b.p).items()}
                extra = sorted(set(t) - set(CLEAN[upgrade])); miss = sorted(set(CLEAN[upgrade]) - set(t)); diff = [k for k in t if k in CLEAN[upgrade] and t[k] != CLEAN[upgrade][k]]
                if miss or diff: bad.append(f"after retry missing/different: {miss + diff}")
                if extra: bad.append("leftover after retry: " + ", ".join(__import__("re").sub(r"stage-\d+", "stage-PID", x) for x in extra))
            return where, bad
        assert b.run("termux", "prog") == 0; return {k: v.replace(b.w, "W") for k, v in tree(b.p).items()}
import collections, concurrent.futures as cf
CLEAN = {u: scene(u, 0, False) for u in (False, True)}
for u in (False, True):
    points = 0; hits = collections.OrderedDict()
    for half in (False, True):
        at = 1
        while True:
            r = scene(u, at, half)
            if r is None: break
            points += 1
            for x in r[1]: hits.setdefault(x, []).append(("half-written " if half and r[0].startswith("write") else "before ") + r[0])
            at += 1
    name = f"3b killed at each of {points} points during {'an upgrade' if u else 'a first install'}"
    report(name, bool(hits), "\n".join(f"{x[:200]}\n    at {len(p)} point(s), e.g. {p[0]}" for x, p in hits.items()) or "nothing lost, retry repairs everything")
print(f"RECORD: attacks={len(rows)-1} broken={sum(rows[1:])} control={'ok' if not rows[0] else 'FAILED'}")
sys.exit(1 if any(rows) else 0)
