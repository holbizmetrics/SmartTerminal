#!/usr/bin/env bash
# Fetch what the app needs to run CURRENT Claude Code (Anthropic's linux-arm64 build, glibc):
#   - Termux's glibc (6 files, ~6 MB) -> glibc/          bundled as assets, unpacked at start
#   - patchelf (a bionic program)     -> arm64-v8a/libpatchelf.so   bundled as a native library
# The Claude Code binary itself (~400 MB) is NEVER bundled: `claude-update` downloads it on
# the phone from downloads.claude.ai and checks it against Anthropic's manifest checksum.
#
# Recipe proven by hand on the S10 on 2026-12-02/03 (README "Current Claude Code"); the route
# is ferrumclaudepilgrim/claude-code-android's, adapted to an app sandbox:
#   - glibc's libc.so.6 carries 24 compiled-in "/data/data/com.termux/files/usr/glibc/etc/"
#     paths (resolv.conf, hosts, nsswitch.conf, ...). They are rewritten, same length, to
#     "/data/data/com.holger.smartterminal/files/". Without it every name lookup failed with
#     EAI_AGAIN even with the DNS preload.
# Each .deb is checked against the SHA256 in its repository index before use, as apt does.
#
# Payloads are gitignored; re-run after a fresh clone.
# On corporate networks with TLS interception: export CURL_FLAGS=--ssl-no-revoke

set -euo pipefail
cd "$(dirname "$0")"

CURL_FLAGS="${CURL_FLAGS:-}"
GLIBC_REPO="https://packages-cf.termux.dev/apt/termux-glibc"
MAIN_REPO="https://packages-cf.termux.dev/apt/termux-main"
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT

curl -fsSL $CURL_FLAGS "$GLIBC_REPO/dists/glibc/stable/binary-aarch64/Packages" -o "$WORK/Packages-glibc"
curl -fsSL $CURL_FLAGS "$MAIN_REPO/dists/stable/main/binary-aarch64/Packages" -o "$WORK/Packages-main"

python3 - "$WORK" "$GLIBC_REPO" "$MAIN_REPO" <<'EOF'
import hashlib, io, os, re, subprocess, sys, tarfile

work, glibc_repo, main_repo = sys.argv[1:4]

def entry(index, name):
    for block in open(index, encoding="utf-8", errors="replace").read().split("\n\n"):
        if re.search(r"^Package: %s$" % re.escape(name), block, re.M):
            get = lambda key: re.search(r"^%s: (.+)$" % key, block, re.M).group(1).strip()
            return get("Version"), get("Filename"), get("SHA256")
    sys.exit("package %s not in %s" % (name, index))

def fetch(repo, index, name):
    version, filename, sha = entry(os.path.join(work, index), name)
    url = repo + "/" + filename
    # curl, not urllib: the package server answers Python's urllib with 403 (seen 2026-12-03).
    target = os.path.join(work, os.path.basename(filename))
    flags = os.environ.get("CURL_FLAGS", "").split()
    subprocess.run(["curl", "-fsSL", *flags, url, "-o", target], check=True)
    data = open(target, "rb").read()
    got = hashlib.sha256(data).hexdigest()
    if got != sha:
        sys.exit("%s: sha256 %s does not match the index (%s) -- not using it" % (name, got, sha))
    print("RECORD: %s %s sha256-ok bytes=%d" % (name, version, len(data)))
    return data

def members(deb):
    off = 8
    assert deb[:8] == b"!<arch>\n"
    while off < len(deb):
        name = deb[off:off+16].decode().strip()
        size = int(deb[off+48:off+58].decode().strip())
        if name.startswith("data.tar"):
            return tarfile.open(fileobj=io.BytesIO(deb[off+60:off+60+size]), mode="r:*")
        off += 60 + size + (size % 2)
    sys.exit("no data.tar in deb")

def extract(tf, path):
    """Read a file from the archive, following symlinks inside it."""
    names = {m.name.lstrip("./"): m for m in tf.getmembers()}
    member, hops = names.get(path), 0
    while member is not None and member.issym() and hops < 5:
        member = names.get(os.path.normpath(os.path.join(os.path.dirname(path), member.linkname)).replace("\\", "/"))
        hops += 1
    if member is None or not member.isfile():
        sys.exit("not found in deb: " + path)
    return tf.extractfile(member).read()

GLIBC = "data/data/com.termux/files/usr/glibc/lib/"
WANTED = ["ld-linux-aarch64.so.1", "libc.so.6", "libm.so.6", "libpthread.so.0", "libdl.so.2", "librt.so.1"]
OLD = b"/data/data/com.termux/files/usr/glibc/etc/"
NEW = b"/data/data/com.holger.smartterminal/files/"
assert len(OLD) == len(NEW) == 42

os.makedirs("glibc", exist_ok=True)
tf = members(fetch(glibc_repo, "Packages-glibc", "glibc"))
for lib in WANTED:
    data = extract(tf, GLIBC + lib)
    if lib == "libc.so.6":
        count = data.count(OLD)
        if count == 0:
            sys.exit("libc.so.6: no compiled-in Termux etc/ path found -- the patch would do nothing, stopping")
        data = data.replace(OLD, NEW)
        print("RECORD: libc etc-path patched=%d remaining=%d resolv_conf_now=%s" % (
            count, data.count(OLD), (NEW + b"resolv.conf") in data))
    with open(os.path.join("glibc", lib), "wb") as handle:
        handle.write(data)

os.makedirs("arm64-v8a", exist_ok=True)
tf = members(fetch(main_repo, "Packages-main", "patchelf"))
with open(os.path.join("arm64-v8a", "libpatchelf.so"), "wb") as handle:
    handle.write(extract(tf, "data/data/com.termux/files/usr/bin/patchelf"))
print("RECORD: payload glibc-files=%d patchelf=1" % len(WANTED))
EOF

echo "Done. Rebuild the app; the .csproj picks the payloads up automatically."
