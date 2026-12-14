#!/usr/bin/env bash
# backup-size-check.sh: does each file in the backup archive have the size it has on the phone?
# Used by install-keeping-home.sh; standalone so it can be tested without a phone
# (tools/test-backup-size-check.sh).
#
#   backup-size-check.sh SIZES_BEFORE SIZES_AFTER ARCHIVE.tar
#
# SIZES_* = "<bytes> <path>" per line, one listing taken before the copy and one after.
# Only STABLE files are judged: same size before and after the copy. A file that grew during
# the copy (a log, a bus watcher's git objects) cannot be judged by size, and is counted, not
# hidden. Checking names only (the old check) passed a truncated file; this catches the
# truncation a broken adb transfer produces. It does NOT catch same-size corruption (no hashes:
# hashing every file on the phone costs minutes); that limit is printed with the result.
#
# Prints one RECORD line; exit 0 = every stable file matches, 1 = mismatch, 2 = bad input.
set -uo pipefail
BEFORE="${1:?sizes before}"; AFTER="${2:?sizes after}"; ARCHIVE="${3:?archive}"
for f in "$BEFORE" "$AFTER" "$ARCHIVE"; do
  [ -s "$f" ] || { echo "RECORD: backup-size-check ERROR empty or missing input: $f" >&2; exit 2; }
done

ARCH_SIZES=$(mktemp)
# GNU tar -tv: "perm owner/group size date time name". Regular files only (perm starts with -).
LC_ALL=C tar -tvf "$ARCHIVE" | awk '$1 ~ /^-/ { size=$3; sub(/^([^ ]+ +){5}/, ""); print size " " $0 }' > "$ARCH_SIZES"

LC_ALL=C awk -v before="$BEFORE" -v after="$AFTER" -v arch="$ARCH_SIZES" '
  function rest(line) { sub(/^[0-9]+ /, "", line); return line }
  BEGIN {
    while ((getline l < before) > 0) { b[rest(l)] = l + 0 }
    while ((getline l < after)  > 0) { a[rest(l)] = l + 0 }
    while ((getline l < arch)   > 0) { t[rest(l)] = l + 0; inarch[rest(l)] = 1 }
    for (p in b) {
      if (!(p in a)) { gone++; continue }            # deleted during the copy: not judged
      if (b[p] != a[p]) { changed++; continue }      # changed during the copy: not judged
      stable++
      if (!(p in inarch)) { bad++; if (shown++ < 5) print "  not in archive: " p > "/dev/stderr"; continue }
      if (t[p] != b[p]) { bad++; if (shown++ < 5) print "  size differs: " p " phone=" b[p] " archive=" t[p] > "/dev/stderr"; continue }
      ok++
    }
    printf "RECORD: backup-size-check stable=%d matched=%d mismatched=%d changed_during_copy=%d deleted_during_copy=%d (sizes only, no hashes)\n", stable, ok, bad, changed, gone
    exit (bad > 0 || stable == 0) ? 1 : 0
  }'
rc=$?
rm -f "$ARCH_SIZES"
exit $rc
