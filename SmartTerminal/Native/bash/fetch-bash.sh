#!/usr/bin/env bash
# Fetch bash from the Termux package repo (a BIONIC build) and lay it out as
# APK-legal lib*.so payloads under Native/bash/<abi>/. Mirrors fetch-node-libs.sh.
#
# Claude Code's shell detection (cli.js NzY) only accepts a shell whose PATH
# STRING contains "bash" or "zsh" — mksh can never qualify — so we ship real bash
# and NodeRuntimeService symlinks files/bin/bash -> nativeLibraryDir/libbash.so
# and sets SHELL.
#
# WHY NOT THE OLD STATIC-MUSL BASH (robxu9/bash-static), replaced 2026-12-02:
# it is unusable under this app's seccomp policy. musl reaches stat()/access()
# via the statx and faccessat2 syscalls, which seccomp blocks on kernel 4.14
# (Samsung S10 5G / Android 12, device-verified). The shell therefore died the
# moment it touched a file: every pipeline exited 159 (SIGSYS) and any PATH
# lookup without a slash killed the shell outright. Termux's bash is built
# against bionic, which uses the permitted syscalls, and fixes all of it.
# Field report + acceptance evidence: ROADMAP F1 / Job B, phone-claude.
#
# Payloads are gitignored; re-run after a fresh clone. The .csproj bundles them
# only when present (Exists() condition, same pattern as libpty.so).
#
# Usage: ./fetch-bash.sh            # both ABIs
#        ./fetch-bash.sh x86_64     # one ABI
# On corporate networks with TLS interception: export CURL_FLAGS=--ssl-no-revoke

set -euo pipefail
cd "$(dirname "$0")"

REPO="https://packages.termux.dev/apt/termux-main"
CURL_FLAGS="${CURL_FLAGS:-}"
ABIS=("${@:-arm64-v8a x86_64}")
[ $# -eq 0 ] && ABIS=(arm64-v8a x86_64)

# APK abi dir -> Termux arch name
arch_for() { case "$1" in arm64-v8a) echo aarch64;; x86_64) echo x86_64;; *) echo "unsupported ABI $1" >&2; exit 1;; esac; }

# Dependency closure, confirmed two independent ways on-device (2026-12-02):
# readelf -d on the real binaries, and the repo index's own Depends fields.
#   bash     -> libandroid-support, libiconv, readline (>= 8.3), termux-tools
#   readline -> libandroid-support, ncurses
#   ncurses / libiconv / libandroid-support -> no further deps
# termux-tools is deliberately NOT fetched: it is prefix-bound shell scripts
# (termux-setup-storage and friends), not a shared library, and nothing in the
# ELF needs it. libc.so / libdl.so come from bionic, i.e. the OS.
PKGS=(bash readline ncurses libiconv libandroid-support)
# Canonical lib names we keep (everything else in the debs is dropped). These
# are the unversioned symlinks inside the debs; cp follows them, so each lands
# as a real file under an APK-legal name. The versioned sonames the ELF actually
# asks for (libreadline.so.8, libncursesw.so.6) are provided at first run by
# NodeRuntimeService.SonameLinks — keep the two lists in sync.
LIBS=(libreadline.so libncursesw.so libiconv.so libandroid-support.so)

for ABI in "${ABIS[@]}"; do
  ARCH=$(arch_for "$ABI")
  WORK=$(mktemp -d)
  echo "== $ABI ($ARCH) -> $WORK"
  curl -fsSL $CURL_FLAGS "$REPO/dists/stable/main/binary-$ARCH/Packages" -o "$WORK/Packages"

  python3 - "$WORK/Packages" "${PKGS[@]}" <<'EOF' > "$WORK/urls"
import re, sys
want = set(sys.argv[2:])
found = set()
for block in open(sys.argv[1], encoding="utf-8", errors="replace").read().split("\n\n"):
    m = re.search(r"^Package: (.+)$", block, re.M)
    if m and m.group(1) in want:
        found.add(m.group(1))
        print(re.search(r"^Filename: (.+)$", block, re.M).group(1).replace(":", "%3a"))
missing = want - found
if missing:
    sys.exit("packages not in index: " + ", ".join(sorted(missing)))
EOF

  mkdir -p "$WORK/rootfs" "$ABI"
  while read -r f; do
    f="${f%$'\r'}"   # Python on Windows ends each printed line with CR; curl rejects it
    curl -fsSL $CURL_FLAGS "$REPO/$f" -o "$WORK/$(basename "${f//%3a/_}")"
  done < "$WORK/urls"

  python3 - "$WORK" <<'EOF'
import glob, io, os, sys, tarfile
work = sys.argv[1]
for deb in glob.glob(os.path.join(work, "*.deb")):
    data = open(deb, "rb").read()
    assert data[:8] == b"!<arch>\n", deb
    off = 8
    while off < len(data):
        name = data[off:off+16].decode().strip()
        size = int(data[off+48:off+58].decode().strip())
        if name.startswith("data.tar"):
            with tarfile.open(fileobj=io.BytesIO(data[off+60:off+60+size]), mode="r:*") as tf:
                # filter= exists from Python 3.12 (and late 3.10/3.11 patch releases)
                kw = {"filter": "tar"} if hasattr(tarfile, "tar_filter") else {}
                tf.extractall(os.path.join(work, "rootfs"), **kw)
            break
        off += 60 + size + (size % 2)
EOF

  USR="$WORK/rootfs/data/data/com.termux/files/usr"
  cp "$USR/bin/bash" "$ABI/libbash.so"
  for lib in "${LIBS[@]}"; do cp "$USR/lib/$lib" "$ABI/"; done

  # Silence the login-shell warning. Whenever this bash starts as a login shell
  # (`bash -l`), it reads SYS_PROFILE, compiled in as /data/data/com.termux/files/usr/etc/profile.
  # (Correction 2026-12-02: the terminal's own pty runs /system/bin/sh -- TerminalPage.FindShell
  # -- not this bash; this bash is the one Claude Code's Bash tool runs. Whether that tool starts
  # it as a login shell was not checked, so where the warning shows is unverified.)
  # That path belongs to another app, so opening it returns EACCES and bash prints
  # "...: Permission denied" as the first line of every terminal session. It is only
  # cosmetic (bash continues, rc=0, device-verified) but it is alarming. Rewriting the literal to an equal-length path that does not
  # exist turns EACCES into ENOENT, which bash skips silently — and unlike passing
  # --noprofile it leaves the user's ~/.bash_profile and ~/.profile working.
  python3 patch-bash-profile.py "$ABI/libbash.so"

  rm -rf "$WORK"
  echo "   $(ls "$ABI" | wc -l) files, $(du -sh "$ABI" | cut -f1)"
done
echo "Done. Rebuild the app; the .csproj picks the payloads up automatically."
