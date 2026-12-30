"""backup-home-in-parts.py against a stand-in for adb that behaves like the real one did on
2026-12-29: it rewrites line breaks, loses the connection in the middle, knows no `xargs -I`,
and starts tar several times per batch. Takes about 90 s.   python tools/test-backup-home-in-parts.py
Cases: steady | dropping | reuse (a cut-off archive with one DAMAGED file of the right size and
time, and one file changed since) | gone (the phone never appears) | unreadable (find
cannot read a folder) | newline (a line break in a name): the last three must NOT report success."""
import json,os,subprocess,sys,random,tarfile,tempfile,shutil,hashlib
tool=os.path.join(os.path.dirname(os.path.abspath(__file__)),"backup-home-in-parts.py")
here=os.environ.get("TEST_ROOT") or tempfile.mkdtemp(prefix="backup-parts-")
bash=r"C:\Program Files\Git\bin\bash.exe" if os.name=="nt" else "bash"
results=[]
if len(sys.argv)>1 and sys.argv[1]=="adb":            # stand-in for adb
    a=sys.argv[2:]; st=os.environ["FAKE_STATE"]; off=os.path.join(st,"off"); n=os.path.join(st,"n")
    if a[:2]==["mdns","services"]:
        if os.path.exists(off):
            left=int(open(off).read())-1
            os.remove(off) if left<=0 else open(off,"w").write(str(left)); sys.exit()
        print("adb-X\t_adb-tls-connect._tcp\t192.168.8.1:%d"%(1000+int(open(n).read()))); sys.exit()
    if a[0] in("connect","disconnect"): sys.exit()
    a=a[2:]
    if os.path.exists(off): sys.stderr.write("adb: device offline\n"); sys.exit(1)
    if a[0]=="get-state": print("device"); sys.exit()
    stdin_bytes=sys.stdin.buffer.read(); cmd=a[2].split(" sh -c ",1)[1][1:-1]
    cmd=cmd.replace("xargs -0 tar","xargs -0 -n 3 tar") # PHONELIKE
    if "-I" in cmd: sys.exit(123)
    if os.environ.get("FAKE_UNREADABLE"):             # find lists the rest, complains, ends with 1
        cmd='find(){ case "$1" in *"/a b") command find "$1" -path "$1/d1" -prune -o "${@:2}"; echo "find: cannot read" >&2; return 1;; esac; command find "$@"; }; '+cmd
    if os.environ.get("FAKE_NEWLINE"):                # Windows cannot hold such a name, so it is added here
        if "%s|%Y" in cmd and stdin_bytes.startswith(b"files/home/a b"): cmd="{ "+cmd.replace(" && echo"," && printf \"5|1|600|regular file|files/home/a b/two\\nlines.txt\\n\"; } && echo")
    r=subprocess.run([bash,"-c",cmd],input=stdin_bytes,stdout=subprocess.PIPE,cwd=os.path.join(st,"phone"))
    k=int(open(n).read())+1; open(n,"w").write(str(k)); out=r.stdout.replace(b"\n",b"\r\n") # like adb on Windows
    if os.environ["FAKE_DROP"]=="1" and k%3==0:       # connection lost in the middle
        open(off,"w").write("1"); sys.stdout.buffer.write(out[:len(out)//2]); sys.stdout.flush(); sys.exit(255)
    sys.stdout.buffer.write(out); sys.stdout.flush(); sys.exit(r.returncode)
def tree(root): return {os.path.relpath(os.path.join(d,f),root).replace("\\","/"):hashlib.sha256(open(os.path.join(d,f),"rb").read()).hexdigest() for d,_,fs in os.walk(root) for f in fs}
def case(name,drop,reuse=False,wait="60",**more):
    st=os.path.join(here,name); shutil.rmtree(st,ignore_errors=True); home=os.path.join(st,"phone/files/home"); random.seed(4)
    for top in ("a b","it's $(x)","ünï",".hid"):
        for i in range(40):
            p=os.path.join(home,top,"d%d"%(i%4)); os.makedirs(p,exist_ok=True); open(os.path.join(p,"f %d"%i),"wb").write(random.randbytes(random.randint(0,30000)))
    os.makedirs(os.path.join(home,"empty")); open(os.path.join(home,"top.txt"),"w").write("x"); open(os.path.join(st,"n"),"w").write("0"); extra=[]
    if reuse:
        t=os.path.join(st,"early.tar"); tf=tarfile.open(t,"w"); tf.add(os.path.join(home),"files/home"); tf.close(); b=open(t,"rb").read(); m=[x for x in tarfile.open(t) if x.isreg() and x.size>5000][1]; b=b[:m.offset_data+9]+b"DAMAGED"+b[m.offset_data+16:]; open(t,"wb").write(b[:len(b)//2]); extra=[t]
        open(os.path.join(home,"a b","d0","f 0"),"wb").write(b"changed since")
    if wait=="3": open(os.path.join(st,"off"),"w").write("999")
    env=dict(os.environ,FAKE_STATE=st,FAKE_DROP=drop,ADB_CMD=json.dumps([sys.executable,os.path.abspath(__file__),"adb"]),BATCH_BYTES="500000",**more,WAIT_SECONDS=wait,PYTHONIOENCODING="utf-8")
    r=subprocess.run([sys.executable,tool,st]+extra,env=env,capture_output=True,text=True,encoding="utf-8")
    fin=[f for f in os.listdir(st) if f.startswith("home-")]; same=False
    if fin:
        x=os.path.join(st,"x"); tarfile.open(os.path.join(st,fin[0])).extractall(x); same=tree(x+"/files/home")==tree(home) and os.path.isdir(x+"/files/home/empty")
    results.append((r.returncode==0 and same) if name in("steady","dropping","reuse") else (r.returncode==3 and not fin and (name!="newline" or "files/home/a b/two" in r.stdout)))
    print("PASS" if results[-1] else "FAIL",name,"rc",r.returncode,"identical",same,"commands",open(os.path.join(st,"n")).read()); print("   "+"\n   ".join((r.stdout+r.stderr).splitlines()[-4:]))
from concurrent.futures import ThreadPoolExecutor
with ThreadPoolExecutor(6) as e: list(e.map(lambda c:case(*c,**{"unreadable":{"FAKE_UNREADABLE":"1"},"newline":{"FAKE_NEWLINE":"1"}}.get(c[0],{})),[("steady","0"),("dropping","1"),("reuse","1",True),("gone","0",False,"3"),("unreadable","0",False,"60"),("newline","0",False,"60")]))
if not os.environ.get("TEST_ROOT"): shutil.rmtree(here,ignore_errors=True)
print("RECORD: backup-in-parts passed=%d failed=%d"%(results.count(True),results.count(False)))
sys.exit(0 if len(results)==6 and all(results) else 1)
