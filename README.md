# SmartTerminal

Android terminal that hosts real developer CLIs — including Claude Code running
in-app — with full predictive-keyboard support and inline rich media. Built with
.NET MAUI (Android), xterm.js, and a native PTY.

## What it does

- **Real PTY** — `libpty.so` (`forkpty()`), so interactive/TUI programs get raw
  mode, `isatty`, resize (SIGWINCH). Claude Code's full-screen UI runs in-app.
- **Predictive keyboards work** — SwiftKey/Gboard word predictions arrive via
  `commitText()`/composing text, which classic terminals drop. A custom
  `InputConnection` captures both paths (and flushes composing text on Enter,
  so a word mid-prediction is never lost).
- **Multi-tab** — independent PTY sessions with a bottom tab bar.
- **Extra-keys bar** — ESC · TAB · arrows (hold to repeat) · sticky Ctrl/Alt
  (off → one-shot → locked) · paste/copy · symbols · scrollback jump. Daily keys
  first; the bar scrolls for the rest.
- **Touch gestures** — pinch-to-zoom font size (persisted); long-press context
  menu: Paste / Copy screen / Copy all / **Select text** (native Android
  selection handles over the buffer — xterm renders to canvas, so DOM-less
  selection needs this overlay).
- **Smart paste** — clipboard text arrives as a bracketed paste; a clipboard
  *image* is saved to cache and its file path is injected (paste screenshots
  straight into Claude Code).
- **Inline rich media** — OSC 1337 (LaTeX via KaTeX, Markdown via marked) and
  OSC 1338 (mermaid / SVG / image / audio) render inline in the stream.
  Emitter: `tools/tcat`. Spec: `docs/OSC-1338-SPEC.md`.
- **Runtime tooling (`phone-home/`)** — deployed into the app's home dir:
  - `stpkg` — dependency-free package manager: https download → sha256 pin →
    `files/opt/<pkg>` → symlink into `files/bin` (on PATH). Registry targets
    must be **aarch64-musl statics** (glibc dies SIGSYS under app seccomp).
  - `git.cjs` — git-shaped CLI over vendored isomorphic-git (status/add/commit/
    log/clone/pull/push/…); unimplemented verbs fail loud, push results are
    inspected so a rejected push can't print success.
  - `bus.cjs` — SecuredChat git-file-bus client (the phone as a fleet node).

## Architecture

```
MainActivity (adjustResize, keep-screen-on)
  └─ TabbedTerminalPage        one PTY + terminal view per tab
       └─ SmartTerminalView    cross-platform surface
            └─ SmartTerminalHandler (Android)
                 ├─ WebView → wwwroot/terminal.html (xterm.js, canvas)
                 │    JS → C#: console.log("smartterm:type:base64") bridge
                 │    C# → JS: EvaluateJavascript(termWrite/termResize/…)
                 ├─ SmartInputEditText  invisible 1×1 overlay = the ONE IME
                 │    target (the WebView is deliberately non-focusable, so
                 │    keyboard input has a single, predictable path)
                 └─ ExtraKeysBar
       PtyServiceFactory → PtyService (libpty) — pipe-shell fallback exists
```

## Load-bearing platform constraints

> **This app inherits Termux's compiled-in paths but not Termux's filesystem.**
> Node, Bash and the Termux debs all carry hard-coded `/data/data/com.termux/...`
> paths (node's default shell, bash's system profile, …) that are unreachable
> here. When something fails with EACCES, a silent non-zero exit, or "works only
> through a wrapper", ask first: *which compiled-in Termux path is it reaching for?*
> (Wording: the on-device `phone-claude` session's, 2026-12-02; Codex asked for it
> in the first-run notes.)

1. **`targetSdk 28`** — exec from the app data dir is allowed (SELinux blocks it
   on 29+). This is what makes runtime installs (`stpkg`) possible at all.
2. **musl, not glibc** — static *glibc* binaries install fine and die with
   SIGSYS ("Bad system call") under the app-sandbox seccomp filter. Static
   *musl* aarch64 binaries run. (Registry keeps a flagged glibc specimen: jq.)
   **Narrowed 2026-12-02:** only *narrow-syscall* static-musl tools run (fd,
   curl). musl reaches stat/access via `statx`/`faccessat2`, which this seccomp
   filter blocks on kernel 4.14 — static-musl bash and python die. Termux
   *bionic* debs are the working source (ROADMAP § Field report 2026-12-02).
3. **WebView canvas rendering** — no DOM text, so Android's native long-press
   selection can't reach terminal output; the select-text overlay provides it.
4. **Bare-command PATH search can SIGSYS the shell** — invoke installed tools
   by absolute path until the shell-side syscall shim lands (ROADMAP P1).
   **2026-12-02:** P1 answered — the fix is a bionic bash, not the shim. It and
   the node default-shell fix (F1, without which no Claude Code hook runs) are on
   branch `claude/gallant-bell-fkOdm`, **not yet built into an APK or verified on
   device**; until then this constraint stands.
   **Later the same day:** the branch is merged and built into an APK. On the
   S10 the app's own start-up self-tests pass for bash 5.3.20, Node v26.13.1 and
   Claude Code 2.1.112, and Claude Code reaches its first-run screen. Not yet
   checked in that build: bare-command PATH search, pipelines, and whether
   Claude Code hooks run.

## Building

```bash
dotnet build SmartTerminal/SmartTerminal.csproj -c Debug              # build
dotnet build SmartTerminal/SmartTerminal.csproj -t:Install -c Debug   # deploy (device via adb; force-stops the app)
```

`wwwroot/` (including `terminal.html`) ships as Android assets — JS changes
need a rebuild + reinstall.

### A fresh clone builds an empty shell: fetch the programs first

Bash, Node, ripgrep and Claude Code are not in git (too large). The project
bundles them only if the files exist, and says nothing when they are missing.
The app then starts with Android's bare `/system/bin/sh`, no `claude`, and a
prompt in `/` where `ls` answers "Permission denied". Run these once per clone,
from `SmartTerminal/`, before building:

```bash
bash Native/bash/fetch-bash.sh arm64-v8a       # bash 5.3 + its libraries (Termux, bionic)
bash Native/node/fetch-node-libs.sh arm64-v8a  # Node + its libraries (Termux), about 95 MB
bash Native/rg/fetch-rg.sh                     # ripgrep
bash Native/git/fetch-git.sh arm64-v8a         # native git 2.56 + curl + their libraries (Termux), about 8 MB
bash ../phone-home/fetch-isogit.sh              # git library for the phone's bus client (phone-home/bus.cjs)
bash Native/python/fetch-python.sh             # PRELIMINARY Python 3.13.11 (one Cosmopolitan file, ~55 MB, sha256-pinned)
bash claude-js/fetch-claude-js.sh              # Claude Code 2.1.112 (needs npm)
```

They need `curl`, `python3` and `npm`, and run in Git Bash on Windows.

Check the result on the device, not by the build's exit code. After the app has
started once:

```bash
adb logcat -d -s SmartTerminal.Node
```

A complete build logs seven lines ending in `OK`: bash self-test, rg self-test,
git self-test, node self-test, certificate export, claude self-test, python self-test.
A line saying `node unavailable` or `not bundled` names what is missing.

**Python is preliminary** (decided 2026-12-03, to be replaced). It is CPython 3.13.11 as a
single Cosmopolitan file from `metaist/cosmo-python` (MIT), plus a DNS shim
(`Native/python/sitecustomize.py`) because Android has no `/etc/resolv.conf`. Pure-Python
packages and `pip install --user` work. Compiled extension modules (numpy, cryptography,
Pillow, ...) cannot load. PCLA's selftest under it on the device (2026-12-03, by the phone
session): 49/56 at first; the two subprocess failures were not Python at all but missing git
helper links (`git-upload-pack: inaccessible or not found`, now fixed for all 146 names, see
`Native/git/git-core-links.txt`). With the links: 53/56, the remaining three are PCLA content,
not the phone. The likely successor is Termux's bionic CPython, which can load extensions.

### Current Claude Code (`claude-new`, TRIAL, 2026-12-03)

The bundled `claude` is 2.1.112, the last pure-JavaScript release. Newer releases are one
native linux-arm64 program built against glibc, which Android does not have. On the S10 this
now runs, by hand, as `claude-new` (2.1.334, logged in, Opus 5.5 answering). It is not yet
installed by the app; the launcher is `Native/claude-glibc/claude-new`. What it took, each
found by the step failing on the device:

1. Anthropic's official binary (`downloads.claude.ai/claude-code-releases/<ver>/linux-arm64/claude`,
   checked against that release's `manifest.json`) plus Termux's glibc libraries, with the
   binary's loader repointed by `patchelf` to our copy (recipe: ferrumclaudepilgrim/claude-code-android).
2. `TMPDIR` set to the app's folder: Android has no `/tmp` (`EROFS mkdir '/tmp'`).
3. glibc's own name lookup reads `resolv.conf`, `hosts`, `nsswitch.conf` from a compiled-in
   Termux path. The DNS preload alone was not enough (`EAI_AGAIN`); the 24 `.../glibc/etc/`
   paths in `libc.so.6` are rewritten, same length, to `/data/data/com.holger.smartterminal/files/`,
   where those three files now live.
4. `XDG_RUNTIME_DIR` set to a private folder (`files/run`, mode 700), otherwise cross-session
   messaging switches itself off.

It keeps its own settings in `~/.claude-new`, so the working `claude` is untouched. Next: an
installer in the app, so a fresh install gets it too (the binary is ~400 MB, so it is
downloaded on the phone, never bundled).

Two things that broke on 2026-12-02 and how to recognise them:

- **`node self-test FAILED ... libicui18n.so.NN not found`**: Termux moved to a
  newer ICU library. Add the new number to `SonameLinks` in
  `Services/NodeRuntimeService.cs` (it lists 78 and 79 today).
- **Claude Code prints `UNABLE_TO_GET_ISSUER_CERT_LOCALLY`**: Node is not using
  its built-in certificate list. The app now writes that list to
  `files/etc/cacert.pem` at start and sets `SSL_CERT_FILE`. By hand, in the
  terminal:

  ```bash
  node -p 'require("tls").rootCertificates.join("\n")' > ../ca.pem
  export SSL_CERT_FILE=$HOME/../ca.pem
  ```
- **Claude Code starts, then every request fails with
  `API Error: Unable to connect to API (UND_ERR_INVALID_ARG)`**: the variable
  `NODE_EXTRA_CA_CERTS` is set. Claude Code 2.1.112 reacts to it by building
  its own connection object, which this Node refuses. `unset
  NODE_EXTRA_CA_CERTS` and start `claude` again. Do not set it in this app.

### Updating the app without losing the phone's environment

Everything a session builds on the phone lives in the app's private storage
(`files/home`): cloned repos, the Claude Code login, `CLAUDE.md`, memory,
anything installed under `~/opt`. Android deletes that storage when the app is
uninstalled.

**`-t:Install` uninstalls the old app by itself when the signing key differs.**
It does not stop and ask. This happened on 2026-12-02: the phone ran a build
signed with another key, the phone's log shows `signatures do not match
previously installed version` followed by a package delete issued by adb, and
the whole home folder was gone. A Debug build is signed with the debug key of
the machine that built it, so builds from two machines, or a CI build and a
local build, never update each other.

The script that does all of this in the right order, and stops if the backup
does not match the phone:

```bash
tools/install-keeping-home.sh [adb-serial]
```

It ends with `RESULT: UPDATED in place` or `RESULT: REPLACED` plus the restore
command. Backups go to `../SmartTerminal-phone-backups/`. The same steps by
hand, before installing over an app that has been used:

1. Back up the home folder to the PC (works for Debug builds, which allow
   `run-as`):

   ```bash
   adb exec-out run-as com.holger.smartterminal tar -cf - files/home > smartterminal-home.tar
   ```

2. Install. If the app's first-install time changed, it was a fresh install:

   ```bash
   adb shell dumpsys package com.holger.smartterminal | grep -E "firstInstallTime|lastUpdateTime"
   ```

3. Only if it was a fresh install, restore:

   ```bash
   adb exec-in run-as com.holger.smartterminal tar -xf - < smartterminal-home.tar
   ```

Work that matters should also leave the phone by itself: push repos, and send
notes over the bus.

## More

- `ROADMAP.md` — shipped state, field-test gaps (P1–P6), decision log.
- `phone-home/CLAUDE.md` — on-device session notes; bus files are load-bearing.
- `docs/` — OSC 1338 spec and design notes.
