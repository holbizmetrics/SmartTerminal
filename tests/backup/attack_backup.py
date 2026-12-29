"""Can backup-home-in-parts.py say "complete" with something missing? Stand-in for adb = the project's own test file.
usage: attack_backup.py TOOL TESTFILE. A `find` that cannot read one folder is played by a wrapper on PATH: it lists the rest, prints the
error and ends with 1, which is what find does when it meets a folder or entry it cannot read."""
import json,os,sys,subprocess,tempfile,tarfile,socket,hashlib,shutil
from concurrent.futures import ThreadPoolExecutor
tool,fake=map(os.path.abspath,sys.argv[1:3]); root=tempfile.mkdtemp()
wrap=os.path.join(root,"bin"); os.makedirs(wrap); real=shutil.which("find")
open(wrap+"/find","w").write(f'''#!/bin/bash
if [[ "$1" == */project && "$*" == *-print0* ]]; then {real} "$1" -path "$1/secret/deep" -prune -o "${{@:2}}"; echo "find: $1/secret/deep: Input/output error" >&2; exit 1; fi
exec {real} "$@"
'''); os.chmod(wrap+"/find",0o755)
def tree(r): return {os.path.relpath(os.path.join(d,f),r):hashlib.sha256(open(os.path.join(d,f),"rb").read()).hexdigest() for d,_,fs in os.walk(r) for f in fs if not os.path.islink(os.path.join(d,f)) and os.path.isfile(os.path.join(d,f))}
def case(name,make=None,path=None):
    st=os.path.join(root,name); home=st+"/phone/files/home"; os.makedirs(home+"/project/secret/deep")
    for i in range(6): open(home+f"/project/f{i}","wb").write(os.urandom(900))
    open(home+"/project/secret/deep/thesis.txt","w").write("important"); open(st+"/n","w").write("0")
    if make: make(home)
    env=dict(os.environ,FAKE_STATE=st,FAKE_DROP="0",ADB_CMD=json.dumps([sys.executable,fake,"adb"]),WAIT_SECONDS="20",PYTHONIOENCODING="utf-8"); env["PATH"]=(path+":" if path else "")+env["PATH"]
    try: r=subprocess.run([sys.executable,tool,st],env=env,capture_output=True,text=True,timeout=70)
    except subprocess.TimeoutExpired: return f"{name:<34} no end after 70 s"
    fin=[f for f in os.listdir(st) if f.startswith("home-")]; lost="no tar"
    if fin:
        x=st+"/x"; tarfile.open(st+"/"+fin[0]).extractall(x); a,b=tree(home),tree(x+"/files/home"); lost=sorted(k for k in a if a[k]!=b.get(k))
    rec=[l for l in r.stdout.splitlines() if "RECORD" in l or "note:" in l or "STOP" in l]
    return f"{name:<34} exit {r.returncode} | {'WRONG: says complete, lost '+str(lost) if r.returncode==0 and lost else 'ok' if not lost else 'refused'} | "+" ; ".join(x[9:120] for x in rec)
def newline(h): open(h+"/project/two\nlines.txt","w").write("x")
def sock(h):
    os.chdir(h+"/project"); s=socket.socket(socket.AF_UNIX); s.bind("agent.sock")
def pipechar(h): open(h+"/project/a|b|c.txt","w").write("x")
def many(h): open(h+"/project/-rf","w").write("x"); os.symlink("nowhere",h+"/project/dead link")
jobs=[("control",),("folder find cannot read",None,wrap),("line break in a file name",newline),("bars in a file name",pipechar),("name like an option, dead link",many)]
with ThreadPoolExecutor(5) as e:
    for x in e.map(lambda j:case(*j),jobs): print(x)
print(case("a socket (note expected)",sock)); shutil.rmtree(root,ignore_errors=True)
