#!/usr/bin/env bash
# Install a Debug build on the phone WITHOUT risking the phone's environment.
#
# Why this exists: `dotnet build -t:Install` uninstalls the installed app by itself
# when its signing key differs from the new build's, and Android deletes the app's
# private storage with it. On 2026-12-02 that removed a whole on-device home folder
# (repos, Claude Code login, notes). This script backs the home folder up to the PC
# first, installs, and then says plainly whether the app was UPDATED or REPLACED.
#
# Usage:  tools/install-keeping-home.sh [adb-serial]
#         tools/install-keeping-home.sh 192.168.8.102:39635
# Backups land in ../SmartTerminal-phone-backups/ (outside the repo), newest last.
# Works for Debug builds only: the backup uses `run-as`, which release builds refuse.

set -uo pipefail
export MSYS2_ARG_CONV_EXCL='*'   # Git Bash must not rewrite /data/... arguments

PACKAGE=com.holger.smartterminal
REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
BACKUP_DIR="$REPO_ROOT/../SmartTerminal-phone-backups"
ADB="${ADB:-adb}"
SERIAL="${1:-}"
ADB_TARGET=()
[ -n "$SERIAL" ] && ADB_TARGET=(-s "$SERIAL")

adb_do() { "$ADB" "${ADB_TARGET[@]}" "$@"; }
first_install_time() { adb_do shell "dumpsys package $PACKAGE | grep firstInstallTime" | tr -d '\r' | sed 's/^ *//'; }

if ! adb_do get-state >/dev/null 2>&1; then
  echo "STOP: adb does not see the phone${SERIAL:+ at $SERIAL}. Nothing was changed." >&2
  exit 2
fi

BEFORE="$(first_install_time)"
BACKUP_FILE=""
if [ -z "$BEFORE" ]; then
  echo "The app is not installed yet: nothing to back up."
else
  mkdir -p "$BACKUP_DIR"
  BACKUP_FILE="$BACKUP_DIR/home-$(date +%Y%m%d-%H%M%S).tar"
  # The question is "did the archive get everything that existed BEFORE the copy started?".
  # Comparing counts taken AFTER the copy failed twice on 2026-12-03: a session's bus watcher
  # kept adding git objects during the copy, so the phone always had more. Files that appear
  # during the copy are not the backup's job; a file listed before and missing from the
  # archive is, unless it was deleted meanwhile (lock files).
  LIST_BEFORE=$(mktemp); LIST_ARCHIVE=$(mktemp); LIST_NOW=$(mktemp)
  adb_do shell "run-as $PACKAGE find files/home" | tr -d '\r' | sed 's:/$::' | sort > "$LIST_BEFORE"
  adb_do exec-out run-as "$PACKAGE" tar -cf - files/home > "$BACKUP_FILE"
  tar -tf "$BACKUP_FILE" 2>/dev/null | sed 's:/$::' | sort > "$LIST_ARCHIVE"
  adb_do shell "run-as $PACKAGE find files/home" | tr -d '\r' | sed 's:/$::' | sort > "$LIST_NOW"
  # missing = listed before, not in the archive, and still on the phone
  MISSING=$(comm -23 "$LIST_BEFORE" "$LIST_ARCHIVE" | comm -12 - "$LIST_NOW")
  N_BEFORE=$(wc -l < "$LIST_BEFORE" | tr -d ' ')
  N_ARCHIVE=$(wc -l < "$LIST_ARCHIVE" | tr -d ' ')
  N_MISSING=$(printf '%s' "$MISSING" | grep -c . || true)
  echo "BACKUP: before_copy=$N_BEFORE in_archive=$N_ARCHIVE missing=$N_MISSING file=$BACKUP_FILE"
  rm -f "$LIST_BEFORE" "$LIST_ARCHIVE" "$LIST_NOW"
  if [ "$N_MISSING" != "0" ] || [ "$N_ARCHIVE" = "0" ] || [ "$N_BEFORE" = "0" ]; then
    printf '%s\n' "$MISSING" | head -5 | sed 's/^/  missing: /' >&2
    echo "STOP: the backup does not hold everything that was on the phone. Not installing." >&2
    exit 3
  fi
fi

# In Git Bash the project path must be handed over in Windows form: path rewriting is
# switched off above for adb's sake, and dotnet reads a bare /d/... as an option.
PROJECT="$REPO_ROOT/SmartTerminal/SmartTerminal.csproj"
command -v cygpath >/dev/null 2>&1 && PROJECT="$(cygpath -w "$PROJECT")"
INSTALL_ARGS=(build "$PROJECT" -t:Install -c Debug)
[ -n "$SERIAL" ] && INSTALL_ARGS+=("-p:AdbTarget=-s $SERIAL")
if ! dotnet "${INSTALL_ARGS[@]}"; then
  echo "STOP: the build or install failed. The backup is at: ${BACKUP_FILE:-none}" >&2
  exit 4
fi

AFTER="$(first_install_time)"
if [ -z "$BEFORE" ]; then
  echo "RESULT: FIRST INSTALL ($AFTER)."
elif [ "$BEFORE" = "$AFTER" ]; then
  echo "RESULT: UPDATED in place. The phone's home folder was kept."
else
  echo "RESULT: REPLACED. The old app was uninstalled and its home folder deleted."
  echo "        before: $BEFORE"
  echo "        after:  $AFTER"
  echo "        Start the app once, close it, then restore with:"
  echo "        adb ${SERIAL:+-s $SERIAL }exec-in run-as $PACKAGE tar -xf - < \"$BACKUP_FILE\""
  exit 5
fi
