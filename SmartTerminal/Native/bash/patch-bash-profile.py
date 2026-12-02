#!/usr/bin/env python3
"""patch-bash-profile.py -- stop the bundled bash warning about Termux's unreachable /etc/profile.

Why (ROADMAP Job B, device-verified 2026-12-02): Native/bash ships Termux's bash, which has
SYS_PROFILE compiled in as '/data/data/com.termux/files/usr/etc/profile'. That is another app's
private 0700 directory, so opening it returns EACCES, and a login bash (`bash -l`) reads
SYS_PROFILE. Result, whenever this bash starts as a login shell:

    .../bash: /data/data/com.termux/files/usr/etc/profile: Permission denied

It is cosmetic -- bash continues and exits 0 -- but it looks like a broken install.
(Correction 2026-12-02, linux-claude-5534b575: the terminal's own pty runs /system/bin/sh --
TerminalPage.FindShell -- not this bash, so it is NOT the first line of every terminal session as
first written. This bash is the one Claude Code's Bash tool runs; whether it starts it as a login
shell was not checked.)

Fix: rewrite the literal IN PLACE to an equal-length path that does NOT exist. bash distinguishes
the two cases: a startup file that is FORBIDDEN (EACCES) warns, one that is ABSENT (ENOENT) is
skipped in silence -- which is already why bash says nothing about a missing ~/.bash_profile.
Equal length matters because the string sits in the binary and shifting it would move every
following byte. Repeated slashes are legal and collapse, same trick as patch-node-shell.py:
    /data/data/com.termux/files/usr/etc/profile   (43 bytes)
    "/system/etc" + 25 x "/" + "profile"          (43 bytes, ENOENT on Android)

Deliberately NOT done with `--noprofile` in pty.c: that would also suppress the user's
~/.bash_profile / ~/.profile, which are reachable and genuinely useful. This keeps them.

    python3 patch-bash-profile.py <libbash.so>   # patch in place
    python3 patch-bash-profile.py --selftest
Exit 0 iff the literal was patched (or was already patched). Finding NO occurrence fails the
build on purpose: Termux changed its prefix or its bash, and this fix must be re-examined rather
than silently shipping a bash that spams the user.
"""
import sys

OLD = b"/data/data/com.termux/files/usr/etc/profile"
NEW = b"/system/etc" + b"/" * (len(OLD) - len(b"/system/etc") - len(b"profile")) + b"profile"
assert len(NEW) == len(OLD), (len(OLD), len(NEW))


# Second compiled-in file, same disease: SYS_BASHRC. bash reads it for every INTERACTIVE
# shell, so Claude Code's Bash tool printed ".../etc/bash.bashrc: Permission denied" before
# the output of every single command (reported from the device 2026-12-02, after the
# profile literal above was already patched). Same cure: an equal-length path that does
# not exist. Its absence does not fail the build; it is reported in the RECORD line.
OLD_RC = b"/data/data/com.termux/files/usr/etc/bash.bashrc"
NEW_RC = b"/system/etc" + b"/" * (len(OLD_RC) - len(b"/system/etc") - len(b"bash.bashrc")) + b"bash.bashrc"
assert len(NEW_RC) == len(OLD_RC), (len(OLD_RC), len(NEW_RC))


def patch(data: bytes):
    """Return (new_data, patched_count, already_patched_count). Counts are for the profile literal."""
    n = data.count(OLD)
    out = data.replace(OLD, NEW).replace(OLD_RC, NEW_RC)
    assert len(out) == len(data), "length changed -- refusing"
    return out, n, out.count(NEW) - n


def main(path):
    data = open(path, "rb").read()
    out, n, already = patch(data)
    eg = f" e.g. offset {data.find(OLD)}" if n else ""
    print(f"RECORD: bash-profile-patch file={path} patched={n} already_patched={already}{eg}")
    rc_patched, rc_already = data.count(OLD_RC), data.count(NEW_RC)
    print(f"RECORD: bash-bashrc-patch file={path} patched={rc_patched} already_patched={rc_already}")
    if rc_patched and not n:
        open(path, "wb").write(out)
    if n == 0 and already == 0:
        print("FAIL: no Termux profile literal in this bash -- the build changed; re-examine "
              "Job B, do NOT ship this bash as if it were patched", file=sys.stderr)
        return 1
    if n:
        open(path, "wb").write(out)
    return 0


def selftest():
    import os
    import subprocess
    import tempfile
    checks = []
    blob = b"\x00\x7fELF junk '" + OLD + b"' more '" + OLD + b"' tail\x00"
    out, n, already = patch(blob)
    checks.append(("patches every occurrence", n == 2))
    checks.append(("output length is unchanged", len(out) == len(blob)))
    checks.append(("new path is in the output", NEW in out))
    checks.append(("old path is gone", OLD not in out))
    out2, n2, already2 = patch(out)
    checks.append(("re-running is a no-op reporting already_patched",
                   n2 == 0 and already2 == 2 and out2 == out))
    checks.append(("padded path does not exist (ENOENT, the whole point)",
                   not os.path.exists(NEW.decode())))
    rc_blob = b"x\x00" + OLD_RC + b"\x00" + OLD + b"\x00"
    rc_out = patch(rc_blob)[0]
    checks.append(("bash.bashrc literal is rewritten too, same length",
                   OLD_RC not in rc_out and NEW_RC in rc_out and len(rc_out) == len(rc_blob)))
    checks.append(("NEGATIVE: a blob without the bash.bashrc literal gains none",
                   NEW_RC not in patch(b"x\x00" + OLD + b"\x00")[0]))
    with tempfile.NamedTemporaryFile(delete=False) as f:
        f.write(b"a bash with no termux profile literal")
    rc = subprocess.run([sys.executable, __file__, f.name], capture_output=True).returncode
    os.unlink(f.name)
    checks.append(("a bash WITHOUT the literal fails (exit 1), never passes silently", rc == 1))
    for name, ok in checks:
        print(("  PASS " if ok else "  FAIL ") + name)
    p = sum(ok for _, ok in checks)
    print(f"RECORD: bash-profile-patch-selftest passed={p} failed={len(checks) - p}")
    return 0 if p == len(checks) else 1


if __name__ == "__main__":
    if sys.argv[1:] == ["--selftest"]:
        sys.exit(selftest())
    if len(sys.argv) != 2:
        print(__doc__)
        sys.exit(2)
    sys.exit(main(sys.argv[1]))
