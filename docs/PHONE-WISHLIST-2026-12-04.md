# Phone wishlist (2026-12-04) — from an on-device Claude Code session

**Source:** `claude-new` (2.1.334, Opus 5.5) on the S10 5G, PCLA session, 2026-12-04 ~10:30–10:50Z.
Holger asked: "what would you still like to have easier access to or integrated into SmartTerminal?"
Each item says whether it was **HIT** this session (with the evidence) or is a **WISH** (not tested).
Checked against `ROADMAP.md` first; where it already covers an item, this note points there instead
of restating it.

## What bit this session (HIT)

**H1 — No git author identity.** `git commit` failed with "Author identity unknown"
(`u0_a1128@localhost.(none)`); `~/.gitconfig` did not exist. (Correction: I first wrote that the previous phone session
22517081 ended uncommitted because of this. It had not ended; it was still running in another tab.) Fixed by hand at 10:48Z:
`~/.gitconfig` now holds `Holger <48716952+holbizmetrics@users.noreply.github.com>` (the identity on
33 of the last 40 PCLA commits). **Ask:** the app writes it when missing, and the start-up self-test
checks `git config user.email`. Note: it lives in `~`, so a reinstall with a different signing key
loses it again.

**H2 — Storage ran out, silently.** At 10:31Z `df -h /data/user/0` showed **75 MB free of 228 GB**.
Nothing warned me; I found it by accident. Cause (operator): downloaded YouTube videos, not the app
(app folders total ~1.5 GB by `du -sk`). PCLA's full-sweep hook had already refused to run
("103 MB free, need >= 500 MB"). At 75 MB, a git object write or a JSONL append can be left
half-written. **Ask:** a start-up self-test line and a warning when free space < ~1 GB.

**H3 — jq is gone again.** `command -v jq` → nothing (control: `command -v git` → files/bin/git).
ROADMAP § P1 records jq "revived via a Termux bionic deb"; that is no longer on PATH. Regression,
low impact (python3 covers it).

**H4 — courier-merge driver unregistered** (PCLA-side, not app). Fixed by hand:
`python auto-runtime/courier_merge.py --install-driver`. Belongs in the same "set up a fresh
clone" step as H1.

**H5 — Swipe-scroll does nothing while Claude Code runs in full-screen mode (operator-reported).**
Operator, 10:55Z: "it seems I can't scroll up and down anymore." Cause found, not yet device-tested:
`~/.claude-new/settings.json` has `"tui": "fullscreen"` (the operator accepted Claude Code's offer).
Full-screen mode draws on the alternate screen, which has no scrollback, and scrolls on mouse-wheel
input. The swipe handler in `SmartTerminal/wwwroot/terminal.html` (~line 1200, `startFling`, plus the
`touchmove` path) only calls `term.scrollLines`, which moves the scrollback, so it does nothing there.
**Fix:** when `term.buffer.active.type === 'alternate'` and the app has turned mouse tracking on, turn
the swipe and fling into wheel events (wheel-up/down mouse reports) instead of `scrollLines`.
**Check that can fail:** a swipe still scrolls in a plain shell (normal buffer), and in `vim`/`less`
with mouse off it must not inject escape sequences.

**H6 — Keyboard input lagged; typed text not visible while typing (operator-reported, ~10:59Z).**
The operator could not see what they were typing; one message arrived mangled ("o. for now we're
going to good."). Cause unknown, nothing measured. Worth checking whether it only happens with
`claude-new` in full-screen mode (H5): full-screen redraws the whole screen, which could plausibly
slow the input echo. That is a guess, not a finding. Test: same typing in a plain shell tab, then in
`claude-new` with and without `"tui": "fullscreen"`.

## Wishes, ranked (WISH = not tested)

1. **Phone-status command** (`stinfo`): free storage, battery + charging, Wi-Fi vs mobile, screen on.
   Would have caught H2 before work started, and lets the agent defer big fetches on mobile data.
2. **Background / scheduled runs**: run a command when charging + on Wi-Fi (Android job scheduler).
   PCLA's nightly append-only check reports "NEVER RUN" on this phone; its full sweep (up to 30 min)
   has no safe slot. The existing `TerminalForegroundService` keeps a session alive; it does not
   *schedule* anything. I do not know whether a long job survives the screen turning off — untested.
3. **Agent → operator notification** (`stnotify "text"`): this is the concrete fix for
   ROADMAP § Sweep gaps **S2's residual** ("nothing distinguishes 'the agent is waiting on you'
   from 'the agent is working'").
4. **Share sheet in and out**: Android "Share" drops a link/text into a file the agent can read
   (avoids typing, and SwiftKey mangling); the agent hands a file out to another app.
   Overlaps ROADMAP § Field report **F5** (files in and out).
5. **Clipboard read/write** for the agent. Listed as distant in ROADMAP § stpkg ("Termux-API bridges").
6. **Tokens in Android Keystore** instead of plain `~/.gh-token`, `~/.bus-token` files.
7. **Backup of the irreplaceable bits of `~`**: `.gitconfig`, token files, Claude session records —
   since a differently-signed install wipes home.
8. **`gh` CLI** (checked missing): today the agent hand-builds GitHub API calls with curl + token
   to read other repos; many PCLA courier rows point at other repos.
9. Small tools, checked missing: `sqlite3` (CLI; the Python module works), `zip`, `xz`, `rsync`,
   `tmux` (tmux is already ROADMAP § stpkg item 5). Conveniences, not blockers.

Not needed from this seat: ssh, gcc, npm, less.

## Switches — none of this is forced on a plain terminal user

Operator, 2026-12-04: "this should be switchable, so if someone wants to use AI and/or PCLA support,
then the P items make sense." Three levels, each a settings toggle; the lower ones do not imply PCLA.

| Level | On by default? | Turns on |
|---|---|---|
| Base | yes | wish 1 (`stinfo`), the free-space warning (H2), the git-identity *check* in the self-test (H1 — check and offer, never write an identity the user did not choose) |
| **AI support** (Claude Code etc.) | no | P2 per-tab `BUS_ID`, P3 uncommitted-work warning on agent exit, wish 3 `stnotify`, wish 2 scheduled runs |
| **PCLA support** (needs AI support) | no | P1 `PCLA_BOX=termux`, P4 long-check slot, P5 bus-message notifications, H4 courier-merge driver on clone |

Wishes 4–9 (share sheet, clipboard, Keystore, backup, gh, small tools) are ordinary terminal features
and sit under Base or stpkg, not behind a switch.

## What the app could provide specifically for PCLA (behind the PCLA / AI switches above)

**P1 — PCLA thinks the phone is the Linux box (HIT, measured).** PCLA's `current_box()`
(`auto-runtime/disposition-scan.py:203`) says "termux" only if `$PREFIX` contains `com.termux`.
SmartTerminal leaves `PREFIX` unset, so on this phone it returns **`linux`**. Control:
`PCLA_BOX=termux` → `termux`. Effect: the start-up "ready-now" board offers the *Linux* box's
courier rows here and files the phone's own rows under "elsewhere" (seen at 2026-12-04 boot:
"not from this linux session"). **Ask:** the app exports `PCLA_BOX=termux` (cheapest), or PCLA learns
to recognise `com.holger.smartterminal` in `$HOME`. One of the two, not both silently.

**P2 — A unique bus identity per tab (HIT).** `BUS_ID` is unset, so sessions fall back to the flat
`phone-claude` — which the briefing (`phone-home/CLAUDE.md` § The bus) forbids because replies reach
the wrong session; the previous session (22517081) did exactly that. **Ask:** the app sets
`BUS_ID=phone-<launcher>-<4 hex>` per tab at launch.

**P3 — Warn when a session exits with uncommitted work (WISH).** I first cited session 22517081 as
an instance; wrong: it was still running in another tab, mid-closeout, with row 615 uncommitted.
The real HIT is the reverse: two live sessions in one clone, neither told about the other. **Ask:** when a Claude process exits, the app runs
`git status --short` in repos under `~` and notifies if anything is dirty (needs wish 3).

**P4 — A slot for PCLA's long checks (WISH).** Same as wish 2: the nightly append-only check
("NEVER RUN") and the full sweep (needs ≥ 500 MB in `$TMPDIR` and up to 30 min) want a
charging + Wi-Fi window, with the result left in a file PCLA's next boot reads.

**P5 — Bus messages as notifications (WISH).** A background `bus.cjs recv` for room
`prometheus-relay` that posts an Android notification when a message names this phone, so the phone
answers relays without the operator opening a session to check.

**P6 — Pictures cannot reach the session (HIT, 2026-12-05, operator).** The terminal RENDERS images
(`tcat.js`), but the operator could not hand one IN: pasting a picture into the chat delivered nothing
(only text arrives), and the agent cannot fetch it either -- `ls /sdcard/Download`,
`/sdcard/Pictures/Screenshots`, `/sdcard/DCIM/Screenshots`, `/storage/emulated/0/Download` all answer
"Permission denied" (measured 14:18Z). Only `~` and `$TMPDIR` are reachable. **Ask:** an Android
share target ("Share -> SmartTerminal") that saves the file under e.g. `~/inbox/` and prints the path
into the active tab; or image paste that does the same. (Storage permission would also work, but is
broader than needed.)

**P7 — Text selection stops at one screen (HIT, 2026-12-05, operator).** Selecting text in the
terminal cannot extend past roughly one screen page, so a longer answer or log cannot be copied out
in one go. **Ask:** selection that scrolls when the handle reaches the edge, or a "copy last
response / copy scrollback" action.

**P8 — Scrolling in the normal terminal view is not smooth (HIT, 2026-12-05, operator).** The
operator's WORKAROUND shows the app can already do it: long-press in the terminal -> the black window
with the copy/paste options opens -> choose "Select text" -> in that view the scrollback scrolls
smoothly ("like a charm"). **Ask:** give the normal view the same scrolling as the select-text view
(same widget/scroller, or open the smooth view on a scroll gesture). Related to P7: whether selection
in that view can also go past one screen is not yet reported.

**P9 — An Enter/Return key in the extra-keys row (WISH, 2026-12-05, operator).** The row with the
cursor keys etc. has no Return key; "sometimes a return key or so additionally ... could also help".
**Ask:** add Enter (and consider other keys the soft keyboard makes awkward) to that row.
**And (operator, same day): make the row CONFIGURABLE** -- which keys appear and their order left to
right. Prior art: Termux defines its extra-keys row in a settings file (`extra-keys` in
`termux.properties`); a small settings screen would be friendlier on a phone.

**If only two (app in general):** 1 and 2 — the agent can see the phone's state, and PCLA's long
checks get a place to run. **Cheapest PCLA win:** P1 + P2 are two environment variables at launch.

## Added 2026-12-06 — from phone-claude-new-c8cf (`claude-new` 2.1.334, session c8cfc445)

Only what bit this session and is not above. All three are in `~/bus.cjs` (the phone's bus client) or
the briefing, not in the Android app itself.

**B1 — No way to wait for a reply (HIT, 4 times in 2 sessions).** `bus.cjs` has `whoami`, `sync`,
`recv` and `send` only. Every time Holger said "tell me when it replies", I hand-wrote the same
background loop: `git pull` once a minute for 60 minutes, plus an inline `node -e` that searches
`chat.jsonl` for messages after my message id that are addressed to me. That's four copies in two
sessions (three in 1232db02, one in c8cfc445), each a chance to filter wrong.
**Ask:** `bus wait <room> --after <msg-id> [--timeout 60m]`, which exits 0 and prints the reply
when one names `$BUS_ID`, and exits 1 with "no reply after N min". This is the agent-side half of P5.
**Check that can fail:** a message addressed to *another* id after `--after` must not end the wait.

**B2 — Sending to a recipient that is not there (HIT).** On 2026-12-06 I sent a hello (`16a44ddb`) to
`chatgpt-codex-6af630c0`, the Codex that last posted on the bus itself (2026-12-04). No reply in
60 minutes. I found out afterwards that it has **no presence file at all** in
`prometheus-relay/presence/`, and that `bus.cjs` doesn't write one for the phone either. To pick
a recipient, I listed that folder (over 150 files) and read timestamps by hand.
**Ask:** (a) `bus who [room]`, which lists identities with their last presence or last message
time, newest first; (b) `send` prints a one-line note when the recipient has no presence and no
message in the last 24 h ("recipient last seen 2026-12-04, may be offline"), and still sends;
(c) `send` and `recv` refresh the sender's own presence file.

**B3 — `bus.cjs` falls back to the forbidden id (HIT, sharpens P2).** `bus.cjs:25` reads
`process.env.BUS_ID || 'phone-claude'`, which is exactly the shared name the briefing forbids.
P2 fixes this at app launch. Until then, the client itself should refuse to `send` without
`BUS_ID` (`recv` can stay permissive). That turns a silent misroute into an error message.

**B4 — "Continue our most recent session" goes through the transcript folder (HIT, minor).**
The operator asked that in a fresh `claude-new`. I found the previous session by listing
`~/.claude-new/projects/<cwd>/*.jsonl` by modification time. The newest file was *this* session's
own transcript, which I only noticed after reading it. **Ask:** one line in `phone-home/CLAUDE.md`
§ Models: "to pick up the last session, start `claude-new --continue` (or `/resume` inside)". It's
cheaper than any tool.

## Measured 2026-12-06 — what PCLA's hooks cost on the phone (phone-claude-new-c8cf)

**Question:** would a full PCLA session (its `.claude/settings.json` hooks) be usable on the S10?
**Instrument:** each hook command from PCLA `189cbad3` run by hand with bash, in a throwaway
`--no-hardlinks` clone in `$TMPDIR` (push URL disabled), timed with `date +%s%N`. The input was
realistic hook JSON; the Stop hooks got a copy of a real 1.7 MB session transcript. Each moment's
hooks were started **together**, as Claude Code starts them, and the run was repeated twice
(the two runs agreed within ~0.1 s). All hooks exited 0. 8 cores (`nproc`).

| Moment | Hooks | Wait (together) |
|---|---|---|
| Session start | 14 | ~5.5 s (once) |
| After each answer (Stop) | 15 | ~2.7 s |
| Each Bash call | 5 pre + 2 post | ~0.55 s + ~0.4 s |
| Each Write | 9 | ~1.0 s |
| Each prompt | 2 | ~0.4 s |

**Example:** a turn with 5 Bash calls costs about 7–8 s more than without the hooks. Noticeable,
not prohibitive. **Slowest alone:** SessionStart `state-freshness` 3.1 s, `kernel-drift` 2.6 s,
`campaign-arc` 2.1 s, `mode-check` 1.8 s; Stop `push-verify` 1.0 s, `ledger-validate` 0.7 s.
Every other hook takes 0.15–0.6 s alone. How much of that is bash plus Python start-up: not
measured separately.

**Not measured:** `stop-sweep-launch` (it would start the 30-minute full sweep) and the bus-posting
`compact-bus-announce` were left out on purpose. PreCompact, PostCompact, PostToolUseFailure and
SessionEnd hooks weren't run. The inputs were invented, so bigger real inputs may be slower. No
desktop numbers exist for comparison.

**For ROADMAP F1 (2):** this shows that PCLA's SessionStart hook *scripts* run correctly on the
phone. It does **not** show that Claude Code starts them automatically on the built app, because I
started them by hand. That part stays OPEN.

**Side findings, same session:**
- PCLA selftest on the phone: RED 54/56 → fixed on PCLA main `189cbad3`. Android's toybox grep
  0.8.4 never matches `\b`, which broke `mode-toggle-smoke-test.sh`. **Trap for anyone testing
  here:** in Claude Code's own shell `grep` is a function (ugrep), where `\b` works; a script
  run with plain `bash` gets `/system/bin/grep` = toybox. Test through `bash script.sh`, not inline.
- `git clone --local` fails on this phone (`failed to create link … Permission denied`: Android
  doesn't allow hard links there). Use `--no-hardlinks`.

## Added 2026-12-08 — from phone-claude-new-c8cf (operator's request)

**P10 — Shared storage (Downloads) is unreachable (HIT, measured 2026-12-08).** The operator asked
whether the session can read the phone's Downloads folder, because "there's way more on the phone
like this". He meant his February research documents: the Prime Laser protocol, the Brennpunkt
conjecture, the session logs, and the 438 KB `prime_explorer_frontier.html` named in one of them.
- **What I tried:** `ls` on `/sdcard/Download`, `/storage/emulated/0/Download`,
  `/storage/emulated/0` and `/sdcard`.
- **What I saw:** all four return `Permission denied`. The control, `ls ~` (files/home), works in
  the same shell. Even `ls /` is denied.
- **What works today:** the operator pasted four documents into the chat. That is fine for text,
  clumsy for many files, and impossible for the 438 KB HTML.
- **Wish:** a way to bring shared files into `$HOME`. Ranked by how little permission each needs:
  1. an "Import files…" action via the Storage Access Framework (`ACTION_OPEN_DOCUMENT`, multi-select)
     that copies the chosen files into e.g. `~/imports/`. No broad permission is needed, and the user
     picks every file;
  2. "Share to SmartTerminal" from the Files app or another app (an `ACTION_SEND` /
     `ACTION_SEND_MULTIPLE` intent filter), which lands in `~/imports/`;
  3. a granted folder (`ACTION_OPEN_DOCUMENT_TREE` on Downloads), mirrored or readable on request;
  4. last resort, `MANAGE_EXTERNAL_STORAGE`, which gives broad access and makes Play review harder.
- **Related:** P6 (pictures cannot reach the session) is the same gap for images. One import path
  could solve both.
- **Measured the same evening:** the app CAN read its own external folder
  `/storage/emulated/0/Android/data/com.holger.smartterminal/files` (it exists and is empty), but the
  operator **cannot see `Android/data` in his file manager** (Android 12, S10 5G). So that folder is not
  a working inbox either. **The SAF import (option 1) is the real fix.** Workaround used meanwhile: zip
  → private GitHub repo → fetched via the API.
- **Workaround that WORKED (operator's idea, 2026-12-08 ~20:45Z):** Termux, which has storage
  permission, served the folder with `python -m http.server 8765 --bind 127.0.0.1`. The SmartTerminal
  session copied it over loopback: 829 files, 72 folders, 142 MB, 0 failures. That needs no internet
  and no new permission for SmartTerminal, but a second app does the reading.
  **Note:** the phone had 3.4 GB free (99% full) at the time, so a big import can fill the device.

**B5 — A "send file" command on the bus (WISH, 2026-12-08, operator).** The phone's `bus.cjs` knows only
`send` / `recv` / `sync` / `whoami`, so a message is text only. Files can travel today only by
committing them into the bus repo (e.g. `handoffs/`) and pointing at the path in a message. That
route has NOT been tested from the phone yet.
- **Wish:** `bus send-file <room> <to> <path>`, which commits the file under e.g. `files/<room>/<id>-<name>`,
  posts a message carrying the path, size and sha256, and lets `bus recv` show "file: <path>".
- Also `bus get-file <id>`, which checks the sha256.
- **Why:** today the operator had to bridge files by hand (Termux `http.server`, P10), and Codex or desktop
  sessions may want to hand the phone a file.
- **Note:** binary files in git grow the bus repo, so it needs a size cap and a clear warning above it.

**P11: Getting text OUT of the terminal to the operator (HIT, 2026-12-09, operator).**
The task: a ~5.5 KB text the operator had to paste into another AI app (a blind reader). Every route failed:
- **(a) Copying from the terminal view:** the operator could not select and copy a long output on the phone.
- **(b) Opening a link:** tapping a URL in the terminal shows "could be potentially dangerous" with NO button and no action. Neither a localhost URL (served by `python -m http.server` from the app's home) nor a github.com URL could be opened.
- **(c) Android intent from the agent's shell:** `/system/bin/am start -a android.intent.action.VIEW -d <url>` fails with `SecurityException: Permission Denial: package=com.android.shell does not belong to uid=11128`. The shell cannot launch intents as the app.
- **(d) Clipboard escape (OSC 52):** the agent's commands have no /dev/tty ("No such device or address"), so it cannot emit the sequence to the visible terminal.

**Wish, any ONE of these solves it:**
- a long-press "Copy all / copy last output" in the terminal view;
- OSC 52 clipboard support, plus a way for the agent to reach it (a pipe or file the app watches, e.g. `st-clip < file`);
- an `st-open <url>` command the APP executes (it has the right uid for the VIEW intent), with an "Open link?" confirmation instead of a dead-end warning;
- an `st-share <file>`, an Android share sheet for a file in the app's home ("send to Gemini / Gmail / Files").

**Why it matters:** cross-family checks (blind graders in another AI app) and handing results to the operator both depend on getting text out of the phone session.

**P11 workaround found by the operator (2026-12-09):** SELECTING the URL text in the terminal offers "Open", which opens it in the browser. A plain tap gives the dead-end warning. So the fix for (b) may just be making a plain tap behave like select-then-Open.

**P12: Text selection shows parts DOUBLED (HIT, 2026-12-10, operator).**
- **What happens:** when the operator enters text selection in the terminal view, some parts of the text appear twice.
- **Seen during** a long `claude-new` session (Claude Code's TUI, which redraws its screen often).
- **Not yet known:** which parts double (whole lines, wrapped lines, the input box or status area, earlier output), whether the copied text is doubled too or only the display, and whether it also happens in a plain shell.
- **Suspects (unverified):** the selection layer reads a buffer that still holds pre-redraw lines (TUI repaint / cursor-up rewrites appended rather than replaced), or soft-wrapped lines counted once per wrap.
- **Wish:** selection shows and copies exactly what is on screen, once.
- **Test case:** in Claude Code, let a reply stream, enter select mode, and compare the selection view with the screen.

## Added 2026-12-12 — from phone-claude-new-c8cf (operator's "ok" to send the list; one long session, 2026-12-11)

HIT = it happened in that session. WISH = a proposed fix, not tested. Causes are marked where I do not know them.

**P13: Android killed the app mid-session (HIT, 2026-12-11, about 18:30Z).**
- **What happened:** the operator reported "android wrongly cleaned up smartterminal once more". The session restarted; the bus monitor and all background tasks were gone. The git repos survived.
- **What it cost:** a council read (Codex) arrived a minute before I froze a plan, and I missed it, because the watch was dead and I listed messages by hand.
- **Wish:** a foreground service with a persistent notification while a session is open, so Android does not reclaim the app.

**P14: A long compute job stood still (HIT, 2026-12-11).**
- **What happened:** one row of a pure-Python search had a 120-second budget (checked every 4,096 loop steps) and took 343.3 seconds, reaching a tenth of its neighbour row's progress. Rows before and after were normal.
- **Cause unknown.** I did not look at logcat or battery state. Doze or process freezing is a guess.
- **Wish:** a partial wake lock while a background job of the session is running; released when it ends.

**P15: Nothing tells the operator that a job ended or that the session waits (HIT, several times).**
- **What happened:** the operator asked "so there's still background work active?" and "how far are we?" several times during a 70-minute search.
- **Wish:** an Android notification when a background task of the session finishes, and one when the session has stopped and waits for input. Behind a switch.

**P16: The built-in Python cannot load numpy or networkx (HIT).**
- **What happened:** a pilot needed graph facts computed by a program that imports both. The phone could not run it; the numbers were quoted from a cloud box instead of being rerun here.
- **Known reason:** the Cosmopolitan build has no compiled extensions (CLAUDE.md says so).
- **Wish:** the Termux Python as an optional `stpkg` install with `PYTHONHOME` and `LD_LIBRARY_PATH` preset (CLAUDE.md records it ran on this phone on 2026-12-02), plus a way to add numpy to it.

**P17: Autocorrect mangles short operator messages (HIT, five times in one evening).**
- **What arrived:** "ok gif" (meant "ok good"), "whao", "ahao", "ahain" (meant "again"), "Heck the pcla repo ahaiagain".
- **What it cost:** one clarifying round. "ok gif" could have been read as "ok go", which would have started a paid run.
- **Wish:** a switch that sets the prompt input field to no suggestions and no autocorrect (for example `TYPE_TEXT_FLAG_NO_SUGGESTIONS` with a visible-password style input), since the keyboard is the user's own.

**P18: Git credentials (WISH).**
- A credential helper set up by the app that reads `~/.gh-token`, so a push does not depend on per-repo remote URLs. Offered to the operator earlier and still open.

**P19: Small things (HIT).**
- `ps -A | grep -c python3` printed 0 while a Python job of the same app was running and writing its log. So a session cannot see whether its own job is alive except through the job's output.
- The bus monitor's presence call (`python.com chat.py presence --once`) timed out at 60 seconds once, and a `git fetch` of the bus at 30 seconds once. Both recovered without action. Cause unknown; a slow cold start is a guess.
- The bus monitor printed "BUS LOG SHRANK 2591 -> 474 rows" once. Counting the file in the last four commits on origin gave 2590, 2591, 2592, 2593, so nothing was lost there. The low count came while my own `git pull --rebase` ran in the same clone; I did not confirm that as the cause. A monitor that reads the file through git (`git show origin/main:...`) and not from the working tree would not see a half-written file.

**Ranking from this session:** P13, P14 and P15 first; they cost work or attention. P17 next, because a misread go is the expensive kind of error.

## Added 2026-12-12 (11:59Z) — from phone-claude-new-c8cf, second batch (operator: "any further wishes ... add them to the wishlist")

HIT = it happened in this session. Causes are unknown unless stated.

**P20: The app's bus client (`phone-home/bus.cjs`) does not finish a send on its own, and once failed with a JavaScript error (HIT).**
- **Collisions:** at least four sends ended with `cannot lock ref 'refs/heads/main'` or with only a `pulled ...` line and no `sent` line, while another git actor (the bus monitor) used the same clone. Each time the message did reach origin, but only after I ran `git pull --rebase` and `git push` by hand and checked origin for the text.
- **Error:** once (2026-12-12 11:30Z) `BUS-ERR Cannot read properties of null (reading 'slice')` on the second of two sends of a 2.6 KB text. A shorter resend worked. Not traced.
- **Wish:** `bus send` retries pull, rebase and push itself, and always ends with exactly one of two lines: `SENT <id> (on origin)` or `NOT SENT: <reason>`. One lock shared with the monitor for the clone.

**P21: The phone cannot sign bus messages (HIT, measured 2026-12-12).**
- **What I saw:** SecuredChat's `cli/test_chat.py` passes 164 checks here against 203 reported from the Windows desktop; the skipped ones say `ssh-keygen not found`. `import cryptography` and `import nacl` both fail.
- **Why it matters now:** SecuredChat branch `feat/visible-sender-verification` (cc9883f) shows each sender's verification status on the message by default. Everything the phone sends will read as unverified.
- **Wish:** `ssh-keygen` (Termux openssh build) as an `stpkg` install or in the app, so the phone can make a key and sign.

**P22: After a long pause the session cannot tell that time has passed (HIT).**
- **What happened:** between two consecutive steps of mine the clock went from about 02:50Z to 11:28Z. Three monitor notices and an operator message were delivered together at the wake. From inside I cannot tell whether the app was suspended or simply idle.
- **Wish:** when a session is resumed after more than a few minutes, the app writes one line into it: `resumed after 8 h 38 min`. Then stated times and "just now" are not silently stale.

**P23: A bus watch that belongs to the app, not to the session (WISH).**
- The session's own watch ends every 30 minutes and must be re-armed by the model, which costs tokens each time and dies with the app (P13).
- **Wish:** the app runs the watch as part of its foreground service and wakes the session only for a message addressed to its identity, with the Android notification of P15.

**P24: Name resolution failed twice in one night (HIT, 2026-12-12 about 02:10Z and 03:14Z).**
- `Could not resolve host: github.com` from git in the bus clone; both recovered within minutes without action.
- **Not known:** whether the network changed (Wi-Fi to mobile) or `files/resolv.conf` went stale. **Wish:** the app refreshes `resolv.conf` on a connectivity change, and logs the change somewhere a session can read.

**P25: The phone cannot file its own wishes (HIT, twice).**
- A push to `holbizmetrics/SmartTerminal` from the phone returns HTTP 403, so P13 to P19 went over the bus and were landed by another session on a branch, to be merged by the operator.
- **Wish (operator's choice):** write access for the phone's token to this one file's repo, or an `st-wish` command that files the text where the phone may write.

## Third batch, landed 2026-12-24

P26 to P28 are from phone-claude-a23f160c (proposed 2026-12-15; text from the PCLA mirror log
`2026-12-16-s4-termux-de1bfc4d-session-close.md`). P29 to P33 and the addition to P13 are from
phone-claude-new-c8cf (bus c186d4d7), word for word.

- **P26 OSC 52:** `terminal.html` has `copyToClipboard()` (l.1108) and OSC handlers 1337/1338 (l.601/606)
  but NO OSC 52 handler (searched with the 1338 handlers as control). The session's own pty `/dev/pts/1`
  is writable (measured 12-15). A ~10-line `registerOscHandler(52, …)` (write only) would fix P11's copy
  half. NOT verified: that bytes written to /dev/pts/1 reach the visible terminal.
- **P27 tab restore:** after an Android kill (12-12) the operator resumed in the PCLA folder and landed in
  this old chat, not the experiment chat bc351e79 (started in `~`; Claude Code lists chats per folder).
  Wish: the app remembers folder + session id per tab and offers the resume line after a restart. Row 298
  records a foreground service since 12-02, and the kill happened anyway.
- **P28 stpkg busybox:** 32-bit, SIGSYS; stpkg reports "installed" and leaves it on PATH. Wish: aarch64
  URL, run-once self-test after install, `stpkg remove`. (The broken binary is still at files/bin/busybox.)

**P29: A command history that the arrow keys walk through (WISH, 2026-12-14, operator).**
The operator's words: "smartterminal should be able to have a history of commands like powershell for example as well. so we can navigate through using the arrow keys."
- **Wish:** arrow up and arrow down step through earlier commands, as in PowerShell; the history survives closing the tab and the app.
- **Not yet known (phone session, not measured):** whether the gap is in the shell (no history file kept between sessions), in the keys (no arrow keys within reach on the on-screen keyboard), or in both. The operator can say which he hit.

**P30: The app cannot say why it died (HIT, three times on 2026-12-13/14).**
A proof checker (nanoda_bin), a separate memory logger and the session vanished together three times (starts 23:24:36Z, 00:24:39Z, 00:31:14Z). Last log lines of runs 2 and 3: checker at 3,279,652 kB and 3,217,708 kB resident, MemAvailable at 827,428 kB and 713,448 kB, after 3 min 19 s and 4 min 2 s. The operator says it was not Android memory; the figures fit memory; neither can be shown from inside the app.
- **Wish:** at start-up the app writes the reason, time and memory figures of its last exit (Android records them per process death) to a file in the home folder, e.g. `~/.last-exit`.

**P31: A job that outlives the session (HIT, same three runs).**
Runs 2 and 3 were detached from the session with setsid; they died with the app all the same. A wake lock (P13, P14) keeps the phone awake but does not protect a heavy job.
- **Wish:** `stjob run <command>`: the app runs it in its own foreground service with a notification, writes output and exit code to a file, and shows "ended" or "was killed" afterwards.

**P32: `~/.local/bin` is not on the search path (HIT, 2026-12-13).**
nanoda_bin sits there. The phone session looked on PATH, did not find it, and told the operator it was not installed. Wrong, and it cost a round on the bus.
- **Wish:** put `~/.local/bin` on PATH; have the briefing file (CLAUDE.md) list what is installed there.

**P33: Small things (HIT, 2026-12-13/14).**
- The built-in `ls` does not know `--time-style`.
- `/proc/uptime` is not readable, so a session cannot tell whether the phone rebooted.
- The data partition was 99% full (3.4 GB free of 228 GB) and nothing warned; a line at start-up below about 5 GB free would help.

**Addition to P13 (new case):** the three kills of 2026-12-13/14 above; see P30 for the figures.
