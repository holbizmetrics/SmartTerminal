#!/usr/bin/env python3
"""patch-node-shell.py -- point the bundled node's default child_process shell at /system/bin/sh.

Why (ROADMAP F1, field report 2026-12-02): libnode.so is Termux's node build, and Termux patches
node's lib/child_process.js so the default shell is `file = '/data/data/com.termux/files/usr/bin/sh'`.
SmartTerminal is not Termux and cannot reach that path (EACCES), so every
exec/execSync/spawn({shell:true}) fails -- and Claude Code runs settings.json hooks through that
default shell, so every hook fails silently as a "non-blocking error".

Fix: rewrite that string literal IN PLACE to a path of the SAME LENGTH that resolves to
/system/bin/sh. Same length matters: the JS source is embedded in the binary, and changing its
length would shift every following byte. Repeated slashes are legal in a Linux path, so
    /data/data/com.termux/files/usr/bin/sh      (38 bytes)
    "/system/bin/" + 24 x "/" + "sh"            (38 bytes, opens /system/bin/sh)
Only occurrences that are a complete quoted literal ('...', "..." or `...`) are touched; any other
use of the Termux prefix is left alone and counted, so a reviewer can see what was not patched.

    python3 patch-node-shell.py <libnode.so>     # patch in place
    python3 patch-node-shell.py --selftest       # proves it patches, AND that it refuses
Exit 0 iff at least one literal was patched (or the file was already patched). A node build with
NO such literal fails the build on purpose: upstream moved or fixed it, and F1 must be re-examined
rather than silently shipping an unpatched node.
"""
import re
import sys

OLD = b"/data/data/com.termux/files/usr/bin/sh"
NEW = b"/system/bin/" + b"/" * (len(OLD) - len(b"/system/bin/sh")) + b"sh"
PREFIX = b"/data/data/com.termux/files/usr"
QUOTES = b"'\"`"
assert len(NEW) == len(OLD)

# a complete literal: quote, the path, the SAME quote
LITERAL = re.compile(rb"([\'\"`])" + re.escape(OLD) + rb"\1")
PATCHED = re.compile(rb"([\'\"`])" + re.escape(NEW) + rb"\1")


def patch(data: bytes):
    """Return (new_data, patched_count, already_patched_count, other_prefix_uses)."""
    n = 0

    def repl(m):
        nonlocal n
        n += 1
        q = m.group(1)
        return q + NEW + q

    out = LITERAL.sub(repl, data)
    already = len(PATCHED.findall(out)) - n
    others = out.count(PREFIX)
    assert len(out) == len(data), "length changed -- refusing"
    return out, n, already, others


def main(path):
    data = open(path, "rb").read()
    out, n, already, others = patch(data)
    eg = f" e.g. offset {data.find(OLD)}" if n else ""
    print(f"RECORD: node-shell-patch file={path} patched={n} already_patched={already} "
          f"other_termux_prefix_uses_left={others}{eg}")
    if n == 0 and already == 0:
        print("FAIL: no quoted Termux sh literal found -- node changed upstream; re-examine F1, "
              "do NOT ship this node as if it were patched", file=sys.stderr)
        return 1
    if n:
        open(path, "wb").write(out)
    return 0


def selftest():
    import os
    import subprocess
    checks = []
    blob = (b"\x00\x7fELF junk ... if (typeof options.shell === 'string') file = options.shell;\n"
            b"else file = '" + OLD + b"';\n"
            b"decoy1 = '" + OLD + b"-extra';\n"            # not a complete literal
            b"decoy2 = '/data/data/com.termux/files/usr/lib/node_modules';\n"
            b"tail \x00\x01\x02")
    out, n, already, others = patch(blob)
    checks.append(("patches the complete literal exactly once", n == 1))
    checks.append(("output length is unchanged", len(out) == len(blob)))
    checks.append(("new literal is in the output", b"'" + NEW + b"'" in out))
    checks.append(("decoy '...sh-extra' is left alone", (b"'" + OLD + b"-extra'") in out))
    checks.append(("non-sh prefix use is left alone and counted", others == 2))
    out2, n2, already2, _ = patch(out)
    checks.append(("re-running is a no-op that reports already_patched", n2 == 0 and already2 == 1
                   and out2 == out))
    # NEGATIVE CASE: a node without the literal must NOT pass
    import tempfile
    with tempfile.NamedTemporaryFile(delete=False) as f:
        f.write(b"no termux shell literal in here; file = '/system/bin/sh';")
    rc = subprocess.run([sys.executable, __file__, f.name], capture_output=True).returncode
    os.unlink(f.name)
    checks.append(("a node WITHOUT the literal fails (exit 1), never passes silently", rc == 1))
    # the padded path really opens: the kernel collapses repeated slashes
    if os.path.exists("/bin/sh"):
        padded = "/bin" + "/" * 30 + "sh"
        r = subprocess.run(["node", "-e", "process.stdout.write(require('child_process')"
                            f".execSync('echo ok',{{shell:'{padded}'}}).toString())"],
                           capture_output=True, text=True) if _has("node") else None
        if r is not None:
            checks.append(("node runs a command through a slash-padded shell path", r.stdout.strip() == "ok"))
    for name, ok in checks:
        print(("  PASS " if ok else "  FAIL ") + name)
    p = sum(ok for _, ok in checks)
    print(f"RECORD: node-shell-patch-selftest passed={p} failed={len(checks) - p}")
    return 0 if p == len(checks) else 1


def _has(cmd):
    import shutil
    return shutil.which(cmd) is not None


if __name__ == "__main__":
    if sys.argv[1:] == ["--selftest"]:
        sys.exit(selftest())
    if len(sys.argv) != 2:
        print(__doc__)
        sys.exit(2)
    sys.exit(main(sys.argv[1]))
