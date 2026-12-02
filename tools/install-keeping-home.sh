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
  adb_do exec-out run-as "$PACKAGE" tar -cf - files/home > "$BACKUP_FILE"
  ON_PHONE=$(adb_do shell "run-as $PACKAGE find files/home | wc -l" | tr -d '\r ')
  IN_ARCHIVE=$(tar -tf "$BACKUP_FILE" 2>/dev/null | wc -l | tr -d ' ')
  echo "BACKUP: on_phone=$ON_PHONE in_archive=$IN_ARCHIVE file=$BACKUP_FILE"
  if [ "$ON_PHONE" != "$IN_ARCHIVE" ] || [ "$IN_ARCHIVE" = "0" ]; then
    echo "STOP: the backup does not match the phone. Not installing." >&2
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
