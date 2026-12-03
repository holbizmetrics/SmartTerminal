#!/usr/bin/env bash
# Fetch the Python the app ships: a Cosmopolitan "APE" build of CPython 3.13.11.
#
# PRELIMINARY (operator decision 2026-12-03): this is the build the phone session got
# running first, not the final choice. Its known limit: it cannot load compiled
# extension modules (numpy, cryptography, Pillow, ...; dlopen is unsupported in
# Cosmopolitan libc). Pure-Python packages and pip work. The likely successor is a
# bionic-native CPython (Termux's python, proven on the device 2026-12-02 with PCLA's
# selftest green), which can load extensions but needs ~15 libraries and PYTHONHOME.
#
# Source: github.com/metaist/cosmo-python (MIT), release 20260119-034107. That project
# publishes no checksums, so the sha256 below is OUR pin, taken 2026-12-03; a changed
# upload fails this script instead of reaching the app.
#
# Payload is gitignored; re-run after a fresh clone.
set -euo pipefail
cd "$(dirname "$0")"

URL="https://github.com/metaist/cosmo-python/releases/download/20260119-034107/python-3.13.11-cosmo.com"
OUT="python-3.13.11-cosmo.com"
SHA256="44d6932bac4f95c6c6e349aec9635a4615d1f50c90e435f1b54c8b8666f3103a"
CURL_FLAGS="${CURL_FLAGS:-}"

if [ -f "$OUT" ] && echo "$SHA256  $OUT" | sha256sum -c --status; then
  echo "RECORD: python-payload already present, sha256 OK ($OUT)"
  exit 0
fi

curl -fsSL $CURL_FLAGS "$URL" -o "$OUT.tmp"
GOT=$(sha256sum "$OUT.tmp" | cut -d' ' -f1)
if [ "$GOT" != "$SHA256" ]; then
  rm -f "$OUT.tmp"
  echo "FAIL: checksum mismatch for $OUT: expected $SHA256, got $GOT. Do NOT ship this file." >&2
  exit 13
fi
mv "$OUT.tmp" "$OUT"
echo "RECORD: python-payload fetched, sha256 OK, $(wc -c < "$OUT") bytes ($OUT)"
