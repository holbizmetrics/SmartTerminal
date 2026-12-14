#!/usr/bin/env bash
# Tests backup-size-check.sh on a real tar made here. Must PASS a good archive and FAIL a
# truncated one (the case the old name-only check let through), so it can come back negative.
set -uo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
W=$(mktemp -d); trap 'rm -rf "$W"' EXIT
cd "$W"
mkdir -p files/home/sub
printf 'hello world\n' > files/home/a.txt
head -c 5000 /dev/zero > files/home/sub/big.bin
printf 'log line\n' > files/home/live.log
printf 'x' > "files/home/sub/with space.txt"
sizes() { find files/home -type f | while read -r p; do echo "$(wc -c < "$p" | tr -d ' ') $p"; done | sort -k2; }

sizes > before.txt
tar -cf good.tar files/home
printf 'more\n' >> files/home/live.log        # grows during the "copy"
sizes > after.txt

pass=0; fail=0
check() { # name expected_exit actual_exit
  if [ "$2" = "$3" ]; then pass=$((pass+1)); echo "PASS $1"; else fail=$((fail+1)); echo "FAIL $1 (want exit $2, got $3)"; fi
}

out=$("$HERE/backup-size-check.sh" before.txt after.txt good.tar 2>&1); rc=$?
check "good archive passes" 0 $rc; echo "   $out" | head -1
echo "$out" | grep -q "changed_during_copy=1" && check "growing log counted, not judged" 0 0 || check "growing log counted, not judged" 0 1

# Truncated copy: same file NAMES, big.bin cut short. The old name-only check would pass this.
cp -r files trunc && head -c 1000 /dev/zero > trunc/home/sub/big.bin
( cd trunc/.. && mkdir -p t2 && cp -r trunc t2/files && tar -cf trunc.tar -C t2 files )
out=$("$HERE/backup-size-check.sh" before.txt after.txt trunc.tar 2>&1); rc=$?
check "truncated archive fails (control)" 1 $rc; echo "$out" | grep "size differs" | head -1

# Missing file in the archive.
mkdir -p m/files && cp -r files/home m/files/ && rm "m/files/home/a.txt" && tar -cf miss.tar -C m files
"$HERE/backup-size-check.sh" before.txt after.txt miss.tar >/dev/null 2>&1; check "missing file fails" 1 $?

: > empty.txt
"$HERE/backup-size-check.sh" empty.txt after.txt good.tar >/dev/null 2>&1; check "empty listing is an error, not a pass" 2 $?

echo "RECORD: test-backup-size-check passed=$pass failed=$fail"
[ $fail -eq 0 ]
