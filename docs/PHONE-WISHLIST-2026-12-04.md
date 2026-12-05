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
