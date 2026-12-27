#!/bin/bash
# Tests phone-home/st-git-token on the desktop, never against GitHub: git's url.<base>.insteadOf
# sends the token-free https://github.com/... URL to a LOCAL bare repo, so `git ls-remote` succeeds
# or fails on purpose. The "token" is a made-up string. Run from the repo root:
#   bash tests/git-token/test_st_git_token.sh
# Cases (drops 2026-12-14): OK only after the check; a token left in another entry -> PARTLY DONE,
# exit 1, no OK line; a failed check restores core.askPass to its EARLIER value and never touches a
# same-named token file of another repo. Each has a control: the OLD script (commit 29d85f8, before the fix) must fail it.
ROOT=$(pwd)
NEW="$ROOT/phone-home/st-git-token"
W=$(mktemp -d)
git show 29d85f8:phone-home/st-git-token > "$W/old-st-git-token"
OLD="$W/old-st-git-token"
TOK="testtoken0123456789abcdef"
pass=0; fail=0
check() { if [ "$2" = 0 ]; then pass=$((pass+1)); echo "PASS $1"; else fail=$((fail+1)); echo "FAIL $1"; [ -n "$3" ] && echo "   $3"; fi; }

git init -q --bare "$W/bare.git"
setup() {   # $1 = case name, $2 = where github.com/o/r.git should lead
  H="$W/$1"; rm -rf "$H"; mkdir -p "$H"
  git init -q "$H/r"
  git -C "$H/r" remote add origin "https://$TOK@github.com/o/r.git"
  HOME="$H" git config --global url."$2".insteadOf "https://github.com/o/r.git"
}
run() { ( cd "$H" && HOME="$H" GIT_TERMINAL_PROMPT=0 bash "$1" "$H/r" > "$H/out" 2>&1; echo $? > "$H/code" ); OUT=$(cat "$H/out"); CODE=$(cat "$H/code"); }
cfg() { git -C "$H/r" config --get "$1"; }

# A. clean success
setup a "$W/bare.git"; run "$NEW"
[ "$CODE" = 0 ] && echo "$OUT" | grep -q '^OK: ' && ! grep -qF "$TOK" "$H/r/.git/config" && [ "$(cfg remote.origin.url)" = "https://github.com/o/r.git" ] && [ -f "$H/.git-token-r" ]
check "success: OK, exit 0, URL clean, token file made" $? "exit $CODE: $OUT"

# B. token also in another entry -> PARTLY DONE, exit 1, no OK line; the working URL change stays
setup b "$W/bare.git"; git -C "$H/r" config foo.note "$TOK"; run "$NEW"
[ "$CODE" = 1 ] && echo "$OUT" | grep -q '^PARTLY DONE' && ! echo "$OUT" | grep -q '^OK: ' && [ "$(cfg remote.origin.url)" = "https://github.com/o/r.git" ]
check "token in another entry: PARTLY DONE, exit 1, no OK line" $? "exit $CODE: $OUT"
setup b0 "$W/bare.git"; git -C "$H/r" config foo.note "$TOK"; run "$OLD"
echo "$OUT" | grep -q '^OK: '
check "control: the OLD script printed OK in that case (so this check can fail)" $? "$OUT"

# C. failed check: earlier core.askPass comes back; another repo's same-named token file untouched
setup c "$W/nowhere.git"; git -C "$H/r" config core.askPass some-old-askpass
echo "other-repos-token" > "$H/.git-token-r"; run "$NEW"
[ "$CODE" = 1 ] && [ "$(cfg core.askPass)" = "some-old-askpass" ] && [ "$(cfg remote.origin.url)" = "https://$TOK@github.com/o/r.git" ] \
  && [ "$(cat "$H/.git-token-r")" = "other-repos-token" ] && [ -z "$(cfg smartterminal.tokenfile)" ] \
  && [ "$(ls -a "$H" | grep -c '^\.git-token')" = 1 ]
check "failed check: askPass restored, URL back, other repo's token file intact, nothing left" $? "exit $CODE askPass=$(cfg core.askPass) file=$(cat "$H/.git-token-r" 2>&1) files=$(ls -a "$H" | grep '^\.git-token' | tr '\n' ' ')"
setup c0 "$W/nowhere.git"; git -C "$H/r" config core.askPass some-old-askpass
echo "other-repos-token" > "$H/.git-token-r"; run "$OLD"
[ "$(cfg core.askPass)" != "some-old-askpass" ] || [ ! -f "$H/.git-token-r" ] || [ "$(cat "$H/.git-token-r")" != "other-repos-token" ]
check "control: the OLD script lost the earlier askPass or the other repo's token file (so this check can fail)" $? "askPass=$(cfg core.askPass)"

# D. never prints the token, in any case above
! grep -rqF "$TOK" "$W"/*/out
check "the token never appears in any output" $?

echo "RECORD: st-git-token-test passed=$pass failed=$fail"
rm -rf "$W"
[ "$fail" = 0 ]
