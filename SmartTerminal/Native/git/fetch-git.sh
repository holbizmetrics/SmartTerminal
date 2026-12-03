#!/usr/bin/env bash
# Fetch native git from the Termux package repo (a BIONIC build) and lay it out as
# APK-legal lib*.so payloads under Native/git/<abi>/. Mirrors fetch-bash.sh.
#
# Recipe: ROADMAP "Route 2c", measured on the device by the phone-claude session on
# 2026-12-02. What it found, and what this script therefore does:
#   - Minimum set is 2 programs + 7 libraries. libcrypto/libssl/libz come with node,
#     libiconv with bash; they are NOT fetched again.
#   - libexec/git-core holds ~150 symlinks back to bin/git. A dereferencing copy of
#     that folder writes ~550 MB. So this script copies exactly TWO programs and the
#     app creates the links at first run (NodeRuntimeService.SetupGit).
#   - The certificate file is not fetched: the app already exports node's list to
#     files/etc/cacert.pem and points GIT_SSL_CAINFO at it.
#   - git's compiled-in shell path (/data/data/com.termux/.../bin/sh) has no env
#     override; patch-git-shell.py rewrites it to /system/bin/sh. Credential helpers,
#     `!` aliases, filters and GIT_SSH_COMMAND all start through that shell.
#
# Payloads are gitignored; re-run after a fresh clone.
# Usage: ./fetch-git.sh            # both ABIs
#        ./fetch-git.sh arm64-v8a  # one ABI
# On corporate networks with TLS interception: export CURL_FLAGS=--ssl-no-revoke

set -euo pipefail
cd "$(dirname "$0")"

REPO="https://packages.termux.dev/apt/termux-main"
CURL_FLAGS="${CURL_FLAGS:-}"
ABIS=("$@")
[ $# -eq 0 ] && ABIS=(arm64-v8a x86_64)

arch_for() { case "$1" in arm64-v8a) echo aarch64;; x86_64) echo x86_64;; *) echo "unsupported ABI $1" >&2; exit 1;; esac; }

# curl (the program) rides along: its library is fetched for git anyway, and an agent
# on the device reaches for curl first (field note 2026-12-02: "no curl").
PKGS=(git curl libcurl pcre2 libngtcp2 libnghttp2 libnghttp3 libssh2)
# Unversioned names inside the debs; cp follows the symlinks, so each lands as a real file.
LIBS=(libcurl.so libpcre2-8.so libngtcp2.so libngtcp2_crypto_ossl.so libnghttp2.so libnghttp3.so libssh2.so)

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

  # Extract ONLY the files we ship. Extracting everything would try to create git-core's
  # ~150 symlinks, which on Windows turn into 150 full copies of the git binary.
  python3 - "$WORK" "${LIBS[@]}" <<'EOF'
import glob, io, os, sys, tarfile
work, libs = sys.argv[1], set(sys.argv[2:])
prefix = "data/data/com.termux/files/usr/"
wanted = {prefix + "bin/git": "bin-git", prefix + "libexec/git-core/git-remote-http": "git-remote-http",
          prefix + "bin/curl": "bin-curl"}
wanted.update({prefix + "lib/" + lib: lib for lib in libs})
got = {}
for deb in glob.glob(os.path.join(work, "*.deb")):
    data = open(deb, "rb").read()
    assert data[:8] == b"!<arch>\n", deb
    off = 8
    while off < len(data):
        name = data[off:off+16].decode().strip()
        size = int(data[off+48:off+58].decode().strip())
        if name.startswith("data.tar"):
            with tarfile.open(fileobj=io.BytesIO(data[off+60:off+60+size]), mode="r:*") as tf:
                members = {m.name.lstrip("./"): m for m in tf.getmembers()}
                # Every libexec/git-core name that links back to `git` itself. git starts these
                # by name (git-upload-pack for a local clone, git-receive-pack for a local push);
                # the app recreates them all as links at start. Shipping only `git` broke every
                # local clone with "git-upload-pack: inaccessible or not found" (found on the
                # device 2026-12-03 by the phone session, via PCLA's selftest).
                core = prefix + "libexec/git-core/"
                links = sorted(n[len(core):] for n, m in members.items()
                               if n.startswith(core) and "/" not in n[len(core):]
                               and (m.issym() or m.islnk()) and os.path.basename(m.linkname) == "git")
                if links:
                    with open("git-core-links.txt", "w", newline="\n") as handle:
                        handle.write("\n".join(links) + "\n")
                    print("RECORD: git-core-links written=%d e.g. %s" % (len(links), links[:3]))
                for path, out_name in wanted.items():
                    member = members.get(path)
                    hops = 0
                    while member is not None and (member.issym() or member.islnk()) and hops < 5:
                        target = member.linkname
                        if member.issym():
                            target = os.path.normpath(os.path.join(os.path.dirname(member.name.lstrip("./")), target)).replace("\\", "/")
                        member = members.get(target.lstrip("./"))
                        hops += 1
                    if member is not None and member.isfile():
                        with open(os.path.join(work, "out-" + out_name), "wb") as handle:
                            handle.write(tf.extractfile(member).read())
                        got[out_name] = member.size
            break
        off += 60 + size + (size % 2)
missing = sorted(set(wanted.values()) - set(got))
print("RECORD: git-payload wanted=%d extracted=%d e.g. bin-git=%s bytes" % (len(wanted), len(got), got.get("bin-git")))
if missing:
    sys.exit("not found in the debs: " + ", ".join(missing))
EOF

  cp "$WORK/out-bin-git" "$ABI/libgit.so"
  cp "$WORK/out-git-remote-http" "$ABI/libgitremotehttp.so"
  cp "$WORK/out-bin-curl" "$ABI/libcurlexe.so"
  for lib in "${LIBS[@]}"; do cp "$WORK/out-$lib" "$ABI/$lib"; done

  # git's compiled-in shell path is unreachable here and has no env override.
  python3 patch-git-shell.py "$ABI/libgit.so" "$ABI/libgitremotehttp.so"

  rm -rf "$WORK"
  echo "   $(ls "$ABI" | wc -l) files, $(du -sh "$ABI" | cut -f1)"
done
echo "Done. Rebuild the app; the .csproj picks the payloads up automatically."
