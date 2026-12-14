#!/usr/bin/env bash
# Tests phone-home/st-gap-hook off the phone (stand-in files folder via ST_FILES_DIR).
# Run from the repo root: bash tests/gap-hook/test_gap_hook.sh
set -uo pipefail
HOOK="$(cd "$(dirname "$0")/../.." && pwd)/phone-home/st-gap-hook"
W=$(mktemp -d); trap 'rm -rf "$W"' EXIT
export ST_FILES_DIR="$W" HOME="$W/home" ST_GAP_MIN_S=300
mkdir -p "$W/state" "$HOME"
pass=0; fail=0
check() { if eval "$2"; then pass=$((pass+1)); echo "PASS $1"; else fail=$((fail+1)); echo "FAIL $1"; echo "   output: $OUT"; fi; }
run() { OUT=$(printf '{"session_id":"s1","hook_event_name":"%s"}' "$1" | sh "$HOOK"); }
now=$(date +%s)

run UserPromptSubmit
check "first step of a session: silent" '[ -z "$OUT" ]'

echo $((now - 60)) > "$W/state/gap-s1"; run UserPromptSubmit
check "control: 1 min gap stays silent (below 5 min)" '[ -z "$OUT" ]'

echo $((now - 31080)) > "$W/state/gap-s1"; run UserPromptSubmit
check "8 h 38 min gap, no pause log: says unknown" 'echo "$OUT" | grep -q "resumed after 8 h 38 min; whether the app was in the background is unknown"'

echo "$((now - 30600)) $((now - 600))" > "$W/state/pauses.log"
echo $((now - 31080)) > "$W/state/gap-s1"; run UserPromptSubmit
check "with a pause log: background 8 h 20 min of it" 'echo "$OUT" | grep -q "background for 8 h 20 min of it"'

echo "$((now - 99999)) $((now - 90000))" > "$W/state/pauses.log"   # a pause before the gap
echo $((now - 1200)) > "$W/state/gap-s1"; run UserPromptSubmit
check "pause outside the gap: says foreground, idle" 'echo "$OUT" | grep -q "stayed in the foreground"'

echo $((now - 1200)) > "$W/state/gap-s1"; run PreToolUse
check "PreToolUse: JSON additionalContext" 'echo "$OUT" | node -e "let s=\"\";process.stdin.on(\"data\",d=>s+=d).on(\"end\",()=>{const j=JSON.parse(s);process.exit(j.hookSpecificOutput.hookEventName===\"PreToolUse\"&&/resumed after 20 min/.test(j.hookSpecificOutput.additionalContext)?0:1)})"'

# install / uninstall keep the rest of the settings
S="$HOME/.claude/settings.json"; mkdir -p "$HOME/.claude"
echo '{"model":"x","hooks":{"Stop":[{"hooks":[{"type":"command","command":"other"}]}]}}' > "$S"
sh "$HOOK" install >/dev/null; sh "$HOOK" install >/dev/null
n=$(grep -o "st-gap-hook" "$S" | wc -l | tr -d ' ')
check "install twice: exactly 2 entries (PreToolUse + UserPromptSubmit), others kept" '[ "$n" = 2 ] && grep -q "\"model\": \"x\"" "$S" && grep -q "\"other\"" "$S"'
sh "$HOOK" uninstall >/dev/null
check "uninstall: hook gone, others kept" '! grep -q st-gap-hook "$S" && grep -q "\"other\"" "$S"'
echo '{ broken' > "$S"
OUT=$(sh "$HOOK" install 2>&1); rc=$?
check "invalid settings JSON: refused and left untouched" '[ $rc -ne 0 ] && [ "$(cat "$S")" = "{ broken" ]'

echo "RECORD: test-gap-hook passed=$pass failed=$fail"
[ $fail -eq 0 ]
