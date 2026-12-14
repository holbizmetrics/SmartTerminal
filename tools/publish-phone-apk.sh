#!/usr/bin/env bash
# publish-phone-apk.sh: build the app and publish it for st-update (install without the cable).
#
# Publishes to the PUBLIC GitHub prerelease `phone-latest` of holbizmetrics/SmartTerminal,
# replacing its previous files. The v1.0.0 release is never touched. Run it only on purpose:
# anyone can download what it publishes.
#
# The APK is signed with this PC's Android DEBUG key, the same key every adb install used, so the
# phone accepts it as an update (a different key would be refused by Android). It is a Debug build
# on purpose: `run-as` backups (install-keeping-home.sh) only work on debuggable builds.
# EmbedAssembliesIntoApk=true is REQUIRED: a normal Debug build leaves the .NET code out of the APK
# (adb's fast deployment sends it separately), and installed without adb that app would not start.
#
# Usage: tools/publish-phone-apk.sh        (refuses uncommitted changes: the commit names the build)
set -euo pipefail
REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$REPO_ROOT"
if [ -n "$(git status --porcelain -- SmartTerminal phone-home)" ]; then
  echo "STOP: uncommitted changes in SmartTerminal/ or phone-home/. Commit first: the published build is named by its commit." >&2
  exit 2
fi
COMMIT=$(git rev-parse HEAD)
git fetch -q origin
if ! git merge-base --is-ancestor "$COMMIT" origin/main; then
  echo "STOP: $COMMIT is not on origin/main. Push first, so the published build has a public commit." >&2
  exit 2
fi

PROJECT="$REPO_ROOT/SmartTerminal/SmartTerminal.csproj"
command -v cygpath >/dev/null 2>&1 && PROJECT="$(cygpath -w "$PROJECT")"
dotnet build "$PROJECT" -c Debug -p:EmbedAssembliesIntoApk=true

APK=$(ls -t SmartTerminal/bin/Debug/net*-android/com.holger.smartterminal-Signed.apk | head -1)
[ -f "$APK" ] || { echo "STOP: no signed APK found after the build" >&2; exit 3; }
OUT=$(mktemp -d); trap 'rm -rf "$OUT"' EXIT
cp "$APK" "$OUT/SmartTerminal.apk"
( cd "$OUT" && sha256sum SmartTerminal.apk > SmartTerminal.apk.sha256 )
# The APK must hold the .NET code (see above): a missing assembly store = the broken-app build.
if ! unzip -l "$OUT/SmartTerminal.apk" | grep -qE 'lib/arm64-v8a/lib_SmartTerminal\.dll\.so'; then
  echo "STOP: the APK holds no .NET assemblies; it would install as a broken app" >&2
  exit 3
fi

NOTES="Phone build for st-update (not a public release).
commit: $COMMIT
built: $(date -u +%Y-%m-%dT%H:%M:%SZ)
size: $(wc -c < "$OUT/SmartTerminal.apk" | tr -d ' ') bytes, sha256 $(cut -d' ' -f1 "$OUT/SmartTerminal.apk.sha256")"

# Delete and recreate (with its tag), so the tag always points at the published commit:
# editing a release does not move an existing tag.
if gh release view phone-latest -R holbizmetrics/SmartTerminal >/dev/null 2>&1; then
  gh release delete phone-latest -R holbizmetrics/SmartTerminal --cleanup-tag -y
fi
gh release create phone-latest -R holbizmetrics/SmartTerminal --target "$COMMIT" --prerelease \
   --title "Phone build (st-update)" --notes "$NOTES"
gh release upload phone-latest "$OUT/SmartTerminal.apk" "$OUT/SmartTerminal.apk.sha256" -R holbizmetrics/SmartTerminal
echo "PUBLISHED: phone-latest = commit ${COMMIT:0:7}. On the phone: st-update"
