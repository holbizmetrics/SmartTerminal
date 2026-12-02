#!/usr/bin/env python3
"""patch-git-shell.py -- point git's compiled-in shell at /system/bin/sh.

Why (ROADMAP "Route 2c"): Termux builds git with SHELL_PATH
/data/data/com.termux/files/usr/bin/sh. SmartTerminal cannot reach that path, and git has
no environment variable for it. Git starts credential helpers, `!` aliases, filters,
`bisect run`, GIT_SSH_COMMAND and an external pager through that shell, so all of them fail.
A private clone needs a credential helper, so this is not optional for real work.

Fix: the same equal-length rewrite as patch-node-shell.py (repeated slashes are legal in a
Linux path), but for a C string: the path must be followed by a NUL byte. That is what keeps
/.../usr/bin/bash and /.../usr/bin/login, which the binary also holds, untouched.

    python3 patch-git-shell.py <file> [<file> ...]   # patch in place
    python3 patch-git-shell.py --selftest            # proves it patches AND that it refuses
Exit 0 only if every file had at least one literal patched or was already patched. A git
with no such literal fails on purpose: upstream changed, and this must be looked at again.
"""
import sys

OLD = b"/data/data/com.termux/files/usr/bin/sh"
NEW = b"/system/bin/" + b"/" * (len(OLD) - len(b"/system/bin/sh")) + b"sh"
assert len(NEW) == len(OLD)


def patch(data: bytes):
    """Return (new_data, patched_count, already_patched_count)."""
    patched = data.count(OLD + b"\0")
    already = data.count(NEW + b"\0")
    return data.replace(OLD + b"\0", NEW + b"\0"), patched, already


def selftest() -> int:
    sample = b"x\0" + OLD + b"\0y" + OLD[:-2] + b"bash\0" + OLD[:-2] + b"login\0"
    out, patched, already = patch(sample)
    checks = [
        ("patches the exact sh literal", patched == 1 and NEW + b"\0" in out),
        ("leaves bin/bash and bin/login alone", OLD[:-2] + b"bash\0" in out and OLD[:-2] + b"login\0" in out),
        ("keeps the length", len(out) == len(sample)),
        ("second pass reports already patched, patches nothing", patch(out)[1:] == (0, 1)),
        ("NEGATIVE: a file without the literal patches nothing", patch(b"no shell path here\0")[1:] == (0, 0)),
    ]
    failed = 0
    for name, ok in checks:
        print(("PASS " if ok else "FAIL ") + name)
        failed += 0 if ok else 1
    print(f"RECORD: checks={len(checks)} failed={failed}")
    return 1 if failed else 0


def main(argv) -> int:
    if argv == ["--selftest"]:
        return selftest()
    if not argv:
        print(__doc__)
        return 2
    status = 0
    for path in argv:
        data = open(path, "rb").read()
        out, patched, already = patch(data)
        if patched:
            open(path, "wb").write(out)
        print(f"RECORD: git-shell-patch file={path} patched={patched} already_patched={already}")
        if patched == 0 and already == 0:
            print(f"FAILED: no shell literal found in {path}", file=sys.stderr)
            status = 1
    return status


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
