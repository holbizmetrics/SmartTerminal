# Cross-pollination: SmartTerminal ↔ deterministic-terminal (2026-12-12)

Operator go 2026-12-12 ("Go for the cross pollination"). Written by the desktop session after reading
both repos: deterministic-terminal at its last commit `5b7034e` (2026-11-21; README, both specs,
CAPABILITY-MATRIX, the C# sources by name and the parts quoted below), SmartTerminal at `a42fe72` plus
the uncommitted work of 2026-12-12. Every "checked" below names what was read; everything else is a
proposal.

## The two projects in one line each

- **SmartTerminal**: a phone terminal (MAUI, Android) where you type with your own keyboard into a real
  shell, and Claude Code runs on the phone. Its strength is the Android ground work: what may run where,
  glibc patching, keyboard, keep-alive.
- **deterministic-terminal**: a C# terminal that answers commands over the bus WITHOUT any AI. Its
  strength is discipline in code: an allowlist instead of a shell, signed messages, verdicts that
  separate "failed" from "never ran".

## What SmartTerminal can take

| # | Idea | What it is in deterministic-terminal (checked) | What it would fix on the phone | Size |
|---|---|---|---|---|
| T1 | **Unread cursor for the bus** | The agent keeps a per-room, per-identity cursor in the SAME file the python CLI uses (`~/.config/securedchat/cursors/<room>__<identity>`); it advances per message, so a restart never repeats or loses one. | `bus.cjs recv <room> [n]` shows the last n lines, no cursor (read: `bus.cjs` lines 60–70; verbs are sync/recv/send/whoami only). Astra's review flagged this. A `bus unread` verb with the same cursor file would make `busmsg` on the phone exact. | small |
| T2 | **Fresh-identity anchoring** | A new identity in a room with history starts at HEAD (never replays months of backlog); in an EMPTY room the first message is not swallowed: a live bug their test found. | Needed the moment T1 exists: the P2 switch gives every phone session a NEW bus name, so every session is a fresh identity. Without this rule, each would either replay everything or miss the first message. | small, with T1 |
| T3 | **Send with rebase-retry and the send lock** | `GitBusTransport.Send`: pull, append, commit, push with rebase-retry ×3, plus the `.send.lock` the python CLI also uses. | `bus.cjs send` pulls once and throws on a rejected push (it does check the result, read lines 79–87). When two sessions send at the same moment, the second fails instead of retrying. | small |
| T4 | **"error" is not "fail"** | Verdict outcome `pass` / `fail` / `error`: `error` = the check never gave an answer (could not start, timed out); an empty suite is `error`, never `pass`. | The app's start-up self-test (`ToolSelfTest`) and the new `stinfo` print plain lines. Using the three outcomes there would make "git is broken" distinguishable from "git could not be tested". Same idea already used in `st-update` / `st-storage` answers ("error: …" vs "not granted"). | small |
| T5 | **The allowlist as the security model** | `CommandHost`: what is not registered cannot be invoked, locally or over the bus; no shell passthrough; file verbs jailed to a workdir. | The new OSC 1339 channel (app actions from the shell) follows this already: only `storage` and `install` pass `terminal.html`. Worth stating as the rule for every future app action (notifications, file share, P5). | rule only |
| T6 | **The C# bus library inside the app** | `SecuredChat.Bus`: zero NuGet dependencies, net8 BCL only (README: compiles unchanged on net10), runs git through `Process`. Signing calls `ssh-keygen -Y`. | The app itself could read the bus (P5: notifications for messages to you) without a Node script. The app already starts programs through `Process` and has git. **Blocker, checked:** no `ssh-keygen` on the phone (0 mentions in `stpkg.js`; control: 8 git mentions), so the app could read and send but not sign or verify. Unsigned sending is what `bus.cjs` does today, so it is no step back. | medium |

## What deterministic-terminal can take

| # | Idea | Where it is in SmartTerminal | What it would give | Size |
|---|---|---|---|---|
| D1 | **A home on the phone** | The Android ground work: `targetSdk 28` so downloaded programs may run, the patched glibc loader, `stpkg`, the keep-alive service. | deterministic-terminal's `agent` mode could run ON the phone as a bus peer that answers without AI: `ping`, `git-status`, `verify`, free space, battery. The desktop could then ask the phone "are you alive, how full are you" without waking a Claude session (which costs ~5.5 s of hooks per start on the S10, wishlist). | medium |
| D2 | **A real job list** | The phone wishlist and today's `stinfo`. | Its CAPABILITY-MATRIX argues ≥86% of Claude Code's change volume is machinery that needs no model. The wishlist is a concrete set of such jobs: status, free space, which Claude runs, unread count, backup check. A verb set grounded in a real user's asks. | small |
| D3 | **Keep-alive knowledge** | The `TerminalForegroundService`, and today's two fixes: no session teardown when the page disappears (`96f6741` on the old page; 2026-12-12 on the tabbed page), and the notification removed when the last shell ends. | An agent on Android dies with the app unless a foreground service holds it. The lesson that MAUI raises `OnDisappearing` on app switch is exactly the trap an Android port would walk into. | rule only |
| D4 | **Tokens out of `.git/config`** | `st-git-token` + `st-askpass` (2026-12-12): the phone's git cannot start a shell, so `credential.helper` would not run; `core.askPass` is started directly. | `GitBusTransport` runs `git` the same way; on the phone it would meet the same shell-less git. The askPass route is the one that works there. | rule only |

## Order I would take

1. **T1 + T2 together** (unread cursor with correct anchoring) in `bus.cjs`: the smallest change with the
   largest daily effect, and it closes Astra's bus finding.
2. **T3** (retry on a rejected push), same file.
3. **D1** as an experiment: build deterministic-terminal's `agent` for Android and see whether it starts
   inside SmartTerminal. A quick check: it either runs or it shows what is missing.
4. **T6** only after D1: if the C# library runs on the phone in D1, the app can host it for P5.

T4, T5, D3, D4 are rules to keep, not work.

## Honest limits

- Read, not run: nothing of deterministic-terminal was built or executed for this comparison. Its claims
  (19/19, 27/27, 9/9 green) are its own records, not re-checked here.
- "No ssh-keygen on the phone" was checked in `stpkg.js` only, not on the device.
- deterministic-terminal's last commit is 2026-11-21; whether it is still being worked on was not asked.
