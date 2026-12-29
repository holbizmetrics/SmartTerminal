"""Builds a tiny made-up Termux repository (real .deb format, xz) for test_stpkg_termux.js."""
import hashlib, io, os, sys, tarfile
root = sys.argv[1]
second = "second" in sys.argv   # the same repository one update later
USR = "./data/data/com.termux/files/usr/"
index = []

def tar_xz(entries):
    buf = io.BytesIO()
    with tarfile.open(fileobj=buf, mode="w:xz") as tf:
        for name, kind, value in entries:
            info = tarfile.TarInfo(name)
            if kind == "link":
                info.type, info.linkname = tarfile.SYMTYPE, value
                tf.addfile(info)
            else:
                data = value.encode()
                info.size, info.mode = len(data), 0o755 if kind == "exec" else 0o644
                tf.addfile(info, io.BytesIO(data))
    return buf.getvalue()

def package(name, entries, depends="", provides="", scripts=(), bad_hash=False, version="1.0", replaces=""):
    out = b"!<arch>\n"
    members = [("debian-binary", b"2.0\n"), ("control.tar.xz", tar_xz([("./" + s, "exec", "#!/bin/sh\n") for s in scripts])), ("data.tar.xz", tar_xz(entries))]
    for member, body in members:
        out += f"{member + '/':<16}{0:<12}{0:<6}{0:<6}{'100644':<8}{len(body):<10}`\n".encode() + body + (b"\n" if len(body) % 2 else b"")
    path = f"pool/{len(index)}_{version}_aarch64.deb"
    os.makedirs(os.path.join(root, "pool"), exist_ok=True)
    open(os.path.join(root, path), "wb").write(out)
    digest = "0" * 64 if bad_hash else hashlib.sha256(out).hexdigest()
    fields = [("Package", name), ("Version", version), ("Installed-Size", "4"), ("Depends", depends), ("Provides", provides), ("Replaces", replaces), ("Filename", path), ("Size", str(len(out))), ("SHA256", digest)]
    index.append("\n".join(f"{k}: {v}" for k, v in fields if v))

lib = lambda n: (USR + f"lib/{n}", "file", n)
hello = '#!/data/data/com.termux/files/usr/bin/sh\necho "hello 1.0 [$1] lib=$LD_LIBRARY_PATH"\n'
package("shared", [lib("libshared.so.1.0"), (USR + "lib/libshared.so", "link", "libshared.so.1.0"), (USR + "share/man/man1/x.1", "file", "manual")], provides="shared-virtual")
package("onlyhello", [lib("libonly.so"), (USR + "bin/deptool", "exec", "#!/bin/sh\n")], scripts=["postinst"])
package("hello", [(USR + "bin/hello", "exec", hello), (USR + "bin/taken", "exec", hello), (USR + "lib/abs.so", "link", "/data/data/com.termux/files/usr/lib/libonly.so"), (USR + "lib/out.so", "link", "/system/lib64/libc.so")], depends="nosuch | shared-virtual (>= 1.0), onlyhello")
package("other", [(USR + "bin/other", "exec", hello)], depends="shared")
package("broken", [(USR + "bin/broken", "exec", "#!/bin/sh\necho 'CANNOT LINK EXECUTABLE: library libx.so not found'\nexit 1\n")])
package("killed", [(USR + "bin/killed", "exec", "#!/bin/sh\nexit 159\n")])
package("badhash", [lib("bad.so")], bad_hash=True)
package("needsbad", [(USR + "bin/needsbad", "exec", hello)], depends="shared, badhash")
package("escape", [(USR + "../../../../evil.txt", "file", "evil")])
package("foreign", [("./etc/evil.txt", "file", "evil")])
package("missingdep", [lib("m.so")], depends="nowhere")
# --- attacks: each of these tries to get out of the package folder or to harm something else
package("chain1", [(USR + "top/keep", "file", "k"), (USR + "a/b/c/keep", "file", "k"), (USR + "a/b/c/x", "link", "../../../top")])
package("chain2", [(USR + "a/b/c/x/l", "link", "../../../../home")])            # by name: usr/home. Really: files/home
package("chain3", [(USR + "a/b/c/x/l/evil.txt", "file", "evil")])
package("../../evil", [lib("evil.so")])
package("wantsevil", [lib("w.so")], depends="../../evil")
package("inject", [(USR + "bin/inject", "exec", hello), (USR + "bin/$(touch pwned1)", "exec", hello)])
package("inject2", [(USR + "bin/inject2", "exec", "#!/x/$(touch${IFS}pwned2)\n")])
package("same1", [(USR + "bin/same", "exec", hello)])
package("same2", [(USR + "bin/same", "exec", hello.replace("hello", "other"))])
package("dirpkg", [(USR + "share/thing/inside", "file", "x")])
package("filepkg", [(USR + "share/thing", "file", "x"), lib("filepkg.so")])
package("haslink", [(USR + "share/real/f", "file", "mine"), (USR + "share/ln", "link", "real")])
package("vialink", [(USR + "share/ln/f", "file", "yours")])                       # really haslink's share/real/f
package("vialink2", [(USR + "share/ln/g", "file", "g")])
package("leftout", [(USR + "share/x", "link", "/system/x"), (USR + "lib/leftout.so", "file", "x")])
package("foldery", [(USR + "share/x/f", "file", "x")])
package("turns", [(USR + "share/turn", "file", "x")] if second else [(USR + "share/turn/a", "file", "x")], version="2.0" if second else "1.0")
moved = [lib("moved.so")]
package("mover", [lib("mover.so")] + ([] if second else moved), version="2.0" if second else "1.0")
package("taker", [lib("taker.so")] + (moved if second else []), depends="mover", replaces="mover (<< 2.0)", version="2.0" if second else "1.0")
folder = os.path.join(root, "dists/stable/main/binary-aarch64")
os.makedirs(folder, exist_ok=True)
open(os.path.join(folder, "Packages"), "w", newline="\n").write("\n\n".join(index) + "\n")
