# SmartTerminal — Roadmap

A .NET MAUI Android terminal that renders rich media inline (OSC 1338) and aims to
host developer CLIs (notably Claude Code). This roadmap records what's shipped, the
known limitations, and the architecture decisions for what's next — including a
cross-session architecture review (2026-05-23) that corrected the original plan.

## Read first if you are an agent working inside SmartTerminal (added 2026-12-02)

From phone-claude's on-device field report (bus `80f68175`, S10 5G / Android 12 / kernel 4.14) —
the context it says it wished it had been handed on day one.

1. **This app inherits Termux's compiled-in paths but not Termux's filesystem.**
   `/data/data/com.termux/files/usr` is baked into binary after binary pulled from Termux, and on
   the device it is another app's private 0700 directory (EACCES). Seen so far: node's default
   child_process shell (F1), bash's SYS_PROFILE (Job B), Termux python's PYTHONHOME. Three multi-hour
   problems were this one problem. Standard fix: an equal-length in-place string rewrite, padded
   with redundant slashes (`patch-node-shell.py`, `patch-bash-profile.py`); check anything new
   from Termux for the prefix before debugging its symptoms.
2. **Failure here is usually silent, not loud.** Settings.json hooks fail as
   `hook_non_blocking_error` and the agent is told nothing (F1); static-musl binaries print a
   perfect `--help` and then die on real work (exit 159, SIGSYS); GitHub's contents API answers
   HTTP 200 with an empty body for files over 1 MB. "It printed no error" is worth nothing — only
   "I did real work with it and checked the result" counts.
3. **Before any irreversible write, assert the read was COMPLETE, not merely successful** (fetched
   bytes == reported size). Collect HTTP chunks as Buffers, never `str += chunk` (splits UTF-8).
4. **A dependency closure is not delivered until the packaging manifest names every member**
   (`SmartTerminal.csproj` decides what ships; a test that loads libs from elsewhere cannot see a gap).
5. **Termux bionic debs are the right source for tools; static-musl is a dead end** under this
   seccomp policy (musl's stat/access use the blocked statx/faccessat2). Their unreachable
   DT_RUNPATH needs no patchelf: RUNPATH is searched after LD_LIBRARY_PATH, which the app sets.
   **The static-musl bash also fails QUIETLY:** `$(...)` command substitution returns an EMPTY
   string with exit code 0 (the child is killed by seccomp, bash reports success; `set -e` and
   `set -u` cannot catch it), while pipes crash loudly (159). Measured on device 2026-12-02
   (phone-claude, bus `b71255ec`): `$(dirname /a/b/c)` -> empty, rc=0. **Symptom: a path with a
   doubled slash (`//modes.yaml`) or an "obviously set" variable that is empty — check which bash
   is in `files/bin/bash` before debugging the script.** Until F1 + bionic bash ship (F2), every
   fresh session starts on that bash, so results from before a manual shell swap are suspect.
6. **Verify on the device, not by reasoning about it.** An acceptance table from the phone beat
   desk analysis twice on 2026-12-02 (F1, Job B), and desk review then caught what the device test
   could not (the .csproj gap) — use both.

## Status (2026-05-23)

**Shipped & verified on emulator + physical device:**
- **Inline rich media via OSC 1338** — mermaid / SVG / image / audio rendered inline
  in the terminal stream (parallel to OSC 1337 LaTeX/Markdown). Spec: `docs/OSC-1338-SPEC.md`.
  CLI emitter: `tools/tcat`. Proven rendering a mermaid diagram on two devices.
- **WebView layout fix** — `TerminalFrameLayout` re-measures children + `GetDesiredSize`
  returns the real constraint, so the xterm.js WebView actually gets dimensions
  (was collapsing to 0×0 → gray screen).
- **Pipe-based shell** — `PipeShellService` spawns `/system/bin/sh` via managed
  `System.Diagnostics.Process` (no NDK / no native code). Runs real commands
  (`echo`, `ls`, `pwd`, `cp`, `ping`, `printf` incl. OSC 1338) and streams output back.
  App-side line discipline (echo / backspace / Enter→run), gated by `IPtyService.EchoesInput`.
- Multi-tab sessions, predictive-keyboard + swipe capture (`SmartInputConnection`),
  UTF-8 output decoding, clipboard/paste, bundled assets (offline-ready).

**Known limitations (pipe shell vs a real PTY):**
- No interactive full-screen TUIs (vim, top, less) — they need a controlling TTY.
- No job control / Ctrl-C signal handling.
- No shell prompt (non-interactive `sh`).
- These are the boundary between "runs commands" and "full terminal" → see Tier 2.

## Load-bearing platform constraints (confirmed)

1. **Exec-from-data-dir is BLOCKED** on `targetSdk` ≥ 29 (Android 10+). SELinux
   (`execute_no_trans` on the `untrusted_app_29+` domain) refuses to `execve` a binary
   under `/data/data/<pkg>/files/`, even with the executable bit set.
   **→ Native executables MUST ship inside the APK's `lib/<abi>/` as `lib*.so`** (the
   package manager only extracts `lib*.so`, to the read-only `nativeLibraryDir`, which
   *is* exec-allowed). A static ELF executable named `libfoo.so` works. Requires
   `android:extractNativeLibs="true"`. This is already how the app ships `libpty`.
2. **`nativeLibraryDir` is read-only at runtime** — anything that needs to write
   (npm cache, configs, a rootfs) goes in `filesDir`/`cacheDir` via env vars
   (`HOME`, `XDG_CACHE_HOME`, `npm_config_cache`, …).
3. **Downloaded binaries still can't exec** — even spawned *from* `nativeLibraryDir`,
   a process can't exec other files it downloaded into the data dir. This bites tools
   whose `npm install` fetches/builds native postinstall binaries.

## Tier 2 — Real PTY (interactive programs)

Goal: run TUIs (vim, and ultimately Claude Code's full-screen UI) with raw mode,
`isatty`, and resize.

- **There is no managed/Java PTY path.** `android.system.Os` omits `openpty`/`forkpty`/
  `posix_openpt`, can't `grantpt`/`unlockpt`/`ptsname` (libc, not syscalls), and has no
  `ioctl` (so no `TIOCSWINSZ` resize). **A small amount of native code is unavoidable.**
- **Already built, correctly:** `Native/pty.c` (`forkpty` + `tcsetattr` + EINTR-safe
  read/write + `kill`/`waitpid` + `ioctl(TIOCSWINSZ)`, ~150 lines) → `libpty.so` per ABI
  via `build_native.sh`, wired in the `.csproj` as `<AndroidNativeLibrary>` with explicit
  `Abi=` and `Condition="Exists(...)"` (graceful degrade to `PipeShellService` when the
  `.so` is absent). Manifest sets `extractNativeLibs="true"`. This is the correct route
  for constraint #1 — confirmed by external review.
- **Build the lib:** the NDK is required only to *compile* `libpty.so`. `sdkmanager`
  needs JDK 17 (this machine has JDK 11), so prefer **downloading the NDK zip directly**
  from Google (no `sdkmanager`, no JDK) and compiling with its bundled `clang`.
- **Validation gate (do this BEFORE any Node work):** build `libpty.so`, switch
  `PtyServiceFactory.Create()` from `PipeShellService` to `PtyService`, and run **`vim`
  (or `htop`) against `/system/bin/sh`**. If `:q`, cursor movement, and resize-on-
  keyboard-show/hide all work → the PTY layer is shippable and Claude Code becomes "just
  packaging." If `vim` renders badly → fix that first; everything downstream (incl.
  Claude Code's full-screen UI) depends on it.
- **TUI throughput caveat:** output currently round-trips as base64 through
  `EvaluateJavascript("termWrite(...)")`. Fine for shell-paced output; may lag under a
  TUI repainting at ~60 Hz (alt-screen buffer, cursor save/restore). Upgrade path if it
  feels sluggish: `WebViewAssetLoader` + a custom scheme / `addJavascriptInterface` to
  post bytes straight into a JS callback (skip the JSON-string detour). Don't pre-optimize.

## Tier 3 — Claude Code

**You don't have to choose local vs. remote — `IPtyService` is the seam that supports
both.** Three implementations behind one interface, `PtyServiceFactory.Create()` picks
by config:
- `PtyService` — local PTY via `libpty.so` (`EchoesInput = true`)
- `PipeShellService` — managed no-NDK fallback (`EchoesInput = false`, UI echoes)
- `SshPtyService` *(future)* — remote transport to a user-owned host (`EchoesInput = true`,
  behaves like a real PTY). A clean drop-in; no architecture change.

**Recommendation (revised after external code review): finish LOCAL first.** The local
PTY layer is *already built and abstracted* — the marginal cost from here is small, so
harvest it. Add `SshPtyService` later as the remote option for users who own a host
(laptop on Tailscale, VPS); OSC 1338 inline rendering works identically over either.
(Earlier review said "thin-client first"; seeing the code flipped it — the local seam is
done, so finishing local is cheaper than starting a new transport.)

### Local Claude Code — the actual remaining gaps
1. **Static Node as `libnode.so`** in `Native/libs/<abi>/`, added to `.csproj` beside
   `libpty.so`. Reference: Termux's ARM64 Node build (reuse recipe or rename the binary).
   **ARM64 is the only field-relevant ABI** — but keep **x86_64 for emulator testing**;
   `armeabi-v7a` can be dropped.
2. **Frozen `node_modules` in assets.** `npm install @anthropic-ai/claude-code` on a dev
   machine, capture the tree, ship as a `MauiAsset`, first-run copy → `AppDataDirectory/`.
   **Runtime `npm install` stays disabled** (postinstall native binaries can't exec —
   constraint #3). Updates ship via app updates.
3. **PATH/HOME wiring** (`pty.c` + C#). Node can't be exec'd as `libnode.so` (argv[0]
   weirdness), so on first run create symlinks in `AppDataDirectory/bin/` → the real
   binaries in `nativeLibraryDir` (`Os.symlink` from managed code), and set the child
   env `PATH` to that `bin/` dir.
4. **Prove the TUI rendering path** (the `vim` gate in Tier 2) — Claude Code is a
   full-screen TUI; if `vim` doesn't render cleanly through xterm.js, Claude Code won't.
   Verify before doing the Node integration.

### NOT proot + rootfs
proot works outside Termux but adds 2-5× ptrace overhead, must itself live in
`nativeLibraryDir`, and can hit SELinux/ptrace denials on some OEM kernels. Static Node +
frozen `node_modules` avoids the entire userland. Only pay for proot if something
genuinely needs POSIX-everywhere.

## Runtime userland — stpkg registry gap targets

Now that stpkg installs + runs musl binaries on-device (`fd 10.2.0` proven; `curl 8.11.0`
landed), the **registry is the multiplier** — each entry is roughly a one-line add that
restores a chunk of Termux muscle-memory. Targets below come from the on-device gap analysis
(2026-07-09), ordered by pain-cost. **Doctrine: aarch64 static *musl* only** — static glibc
installs but is SIGSYS-killed by the `untrusted_app` seccomp filter (the jq specimen).

Priority targets:
1. **git** — the biggest gap. **→ SUPERSEDED 2026-07-13 by Field-test gaps P2 below:**
   static-musl git is ruled out (un-shimmable if it hits a seccomp-killed syscall — the
   bash/faccessat2 class); plan is now git-shaped node CLI over isomorphic-git, then a
   bionic-built git with a node `git-remote-https` helper. The pure-JS isomorphic-git
   **bus client remains the write path that needs no git binary at all** (phone-as-
   securedchat-node — proven live 2026-07-09).
2. **python** — huge blast radius (scripts, glue, data). Static-musl aarch64 CPython slots in
   as a `targz` entry. **→ see P6 caveat below** (static = un-shimmable; verify its
   syscall surface on-device or prefer a dynamic-musl build the shim can hook).
3. **curl** — DONE (v8.11.0, musl-verified, pinned). `wget` similar if wanted.
4. **ssh / sshd** — remote in/out; dropbear static-musl is the classic small choice.
5. **tmux / screen** — session persistence across terminal restarts.
6. **tcc** — tiny static C compiler → on-device builds (full clang is a much bigger ask).

Policy / infra (make the registry safer + broaden what installs):
- **glibc-reject at install** — an stpkg ELF-sniff that refuses static-glibc binaries (musl/
  GLIBC marker + PT_INTERP check) turns the jq-class trap into an install-time error instead of
  a runtime SIGSYS. The laptop ELF-probe used to pin curl is exactly this check — promote it
  into stpkg itself.
- **shared-library loader story** — anything not fully static (Python C-extensions, most Termux
  packages) needs a private `$PREFIX/lib` + loader prefix, the way Termux patches everything.
  Required before dynamic packages are installable.
- **/tmp + FHS shims** — many programs hard-code `/tmp`, `/usr/bin/env`, `/bin/sh`; a stpkg-
  managed `$PREFIX/tmp` + PATH-shims covers most.
- **Termux-API bridges** (clipboard / camera / notifications / sensors) — nice-to-have, distant.

Provenance: on-device Claude Code (Opus 4.7) gap analysis, 2026-07-09, folded back here so it
isn't stranded in a chatlog. curl landed the same day (laptop cross-path verified).

## Field-test gaps (2026-07-13) — from a real on-device Claude Code session

Source: full-session transcript captured on the phone 2026-07-13 (Claude Code 2.1.112,
Fable 5; three repos cloned via isomorphic-git incl. a private one, node smoke test
written+run on-device). Analyzed desktop-side (PCLA session); ranked by how much each
gap distorted the session. Evidence lines cite what actually happened, not theory.

**P1 — Preload the SIGSYS→ENOSYS shim into the SHELL (not just claude).**
Evidence: every external command in the session needed a hand-typed absolute path
(`/system/bin/toybox ls`, `/data/.../bin/node`); bare commands — even `command -v` —
kill the shell silently via seccomp during PATH search (musl `faccessat2`/439 on the
4.14 kernel; the filter SIGSYS-kills where a plain kernel would ENOSYS and musl would
fall back). Same class as close_range/436 (pipes, closed 2026-07-05); the shim is
syscall-agnostic by design, so one wiring retires both. Silent shell death repeatedly
misled BOTH participants (looked like "file wasn't created", "token missing").
Step 1: check whether the bash the Bash tool spawns is musl-DYNAMIC (→ just add
LD_PRELOAD to its env in the alias/env wiring, same move as claude) or STATIC
(→ LD_PRELOAD can't hook it; rebuild bash against bionic, or route the Bash tool
through mksh which is bionic-native). Acceptance: `command -v node` returns; `echo
hi | cat` works; bare `node -v` resolves via PATH.

**P2 — `git` on-device: `git`-shaped node CLI now, bionic git later. (Supersedes the
"static-musl git" registry target above — that route is a TRAP for git specifically:
static ⇒ LD_PRELOAD can't rescue it when it hits a seccomp-killed syscall, and bash
proved that class fires in practice (faccessat2/439 during PATH search). fd/curl
survive as static-musl because their syscall surface happens to be narrow; git's is
broad + flag-rich and can't be cleared in advance. Bionic-linked = allowlist-aligned
by construction — the same wall the 2.1.112 pure-JS pivot escaped.)**
Evidence: every git op in the session was a bespoke ~15-line `node -e` blob
(isomorphic-git + `globalThis.self` shim) rebuilt from CLAUDE.md prose; the session's
final `push` failed (token scope) with the smoke test stranded phone-only.
Route 1 (days): `files/bin/git` as a node .cjs implementing the subset Claude Code
shells out to — status --porcelain / add / commit / log / pull / push / clone /
branch / checkout / rev-parse — over isomorphic-git (standard .git format, stays
compatible with real git later). **→ BUILT + DEPLOYED 2026-07-13: `phone-home/git.cjs`,
37 selftest checks green laptop-side AND on-device (see decision log). DONE — only the
full re-clone (needs a token; shallow clone can't push) remains before push-from-phone.** Unimplemented commands FAIL LOUD ("not implemented
on phone"), never silently no-op. diff is the known hard part (statusMatrix gives
file-level; content diff needs a small JS diff lib). Enablers: ~/.gitconfig
(user.name/email), token from ~/.gh-token.
Route 2 (the real thing): build git itself against bionic with NDK r27c. Preferred
variant 2b: build git WITHOUT curl and provide `git-remote-https` as a node script
speaking git's remote-helper protocol, delegating fetch/push to isomorphic-git —
full local git semantics (real diff/merge/rebase), zero native TLS deps, transport
already field-proven. Sequencing: 1 then 2b; everything from 1 carries into 2b.
Payoff: Claude Code discovers git by shelling out — its whole status/diff/commit/push
loop lights up with no Claude-side change.
*Route 2c, MEASURED ON DEVICE 2026-12-02 (phone-claude, bus `056ae000` closure + `61bfc155`
failure log; ANALYSIS ONLY, no app code — sequenced AFTER the F1 + bionic-bash APK passes):*
ship Termux's prebuilt bionic git 2.56.1 deb as-is (no NDK build, native libcurl TLS). Ran
under the bionic bash: --version, status, log, rev-parse, **diff with content** (the shim's gap),
ls-remote, full https clone; status/log on the 259 MB PCLA repo with no memory trouble.
- **Minimum set: 2 binaries + 7 new libs + 1 cert file = 7.96 MiB/ABI** — `git` (3.6 MB),
  `git-remote-http` (2.1 MB; git-remote-https is a symlink to it), libcurl, libpcre2-8,
  libngtcp2, libngtcp2_crypto_ossl, libnghttp2, libnghttp3, libssh2, + ca-certificates'
  cert.pem. libcrypto.so.3 / libssl.so.3 / libz.so.1 (node) and libiconv.so (bash) are already
  shipped (6.9 MiB/ABI saved); **SonameLinks grows by ZERO** (new libs have unversioned sonames).
  Skip: git-http-push + libexpat (dumb-HTTP push only), less, server-side helpers, perl scripts.
- **Env vars (4):** `GIT_EXEC_PATH` (compiled-in libexec is FATAL), `GIT_CONFIG_NOSYSTEM=1`
  (compiled-in etc/gitconfig is FATAL — every subcommand except `--version`), `GIT_SSL_CAINFO`
  (compiled-in cert.pem is FATAL for https), `GIT_ATTR_NOSYSTEM=1` (gitattributes: warning).
  12 Termux-prefix strings in git, four severities — "fixed the prefix problem" is never done.
- **One unavoidable binary patch:** git's compiled-in SHELL_PATH `.../usr/bin/sh` (F1 again,
  third binary; NO env var). Breaks `!`-aliases, filters, `bisect run`, GIT_SSH_COMMAND, pager.
  Repo hooks are fine (git execs them directly). Same equal-length rewrite as F1, BUT
  `patch-node-shell.py` only matches the path inside JS quotes; in git it is a NUL-terminated
  C string, so the script needs a C-string mode before reuse (as written it would find 0 and
  fail the build — the safe failure). The binary also holds `bin/bash`/`bin/login`: match the
  exact sh literal, not a prefix.
- **TRAP 1 — ~550 MB that still builds:** libexec/git-core has 181 entries, 153 of them
  symlinks to ../../bin/git (`du` shows 15M because it does not follow them). A dereferencing
  `cp` (the fetch-bash.sh idiom, correct for bash's libs) writes 153 copies of 3.6 MB. Ship
  one binary + first-run links. Bash and git need OPPOSITE symlink handling.
- **TRAP 2 — the error blames the wrong part:** GIT_EXEC_PATH must contain `git` itself.
  Modern git runs `git remote-https …` by name; without `git` in the exec dir it resolves
  files/bin/git — the isomorphic-git shim — which answers "'remote-https' not implemented on
  phone" and the clone dies blaming the remote helper. (The shim failing loudly is what made
  this findable.) Native git and the shim must not share a name lookup.
- Method: the closure needed BOTH readelf (the index lists libexpat + less, which main git
  never loads) and the index Depends (readelf alone misses ca-certificates → https dead).
  Also seen: a pool 404 meant a stale local Packages index; a replaced (not appended)
  LD_LIBRARY_PATH in a throwaway test broke node — test harnesses need the wrapper's env rules.

**P3 — Native masked secret input.**
Evidence: the `! echo TOKEN > .gh-token` path failed three times running (accidental
sends of suggested text, SwiftKey autocapitalization hazard, silent shell death per
P1), and the endgame was a live PAT pasted into the chat — the exact leak the path
exists to prevent (second PAT-in-transcript incident; both revoked). Fix: a native
"enter secret → write to file" affordance — Android password-type input (no
autocorrect/autocap/no keyboard learning, never echoed to scrollback), writes 0600.
Only SmartTerminal can close this; Termux can't.

**P4 — Export the real transcript, not the scrollback.**
Evidence: the 2026-07-13 export is 336 KB holding ~23 KB of unique content (~15
redraw copies); the 2026-07-09 curl handoff was redraw-CORRUPTED (forced re-fetch +
re-hash). Claude Code keeps the authoritative session log as .jsonl under
~/.claude/projects/ on-device — an "export session" action shipping that (or a dedup
at capture) makes phone→desktop handoffs clean.

**P5 — Input safety rails.**
Evidence: operator twice accidentally sent Claude's own suggested text as his message
("done, token is in .gh-token" while still searching) → both parties hunted a
nonexistent file. Fix: confirm-step or visible draft state for pasted/multi-line
input; verify the terminal input field really has suggestions+autocap off.

**P6 — Python via stpkg.**
Evidence: PCLA cloned fine but `selftest.py` was unrunnable (node-only sandbox); the
honest smoke test had to be reinvented in node. Static musl-aarch64 Python builds
exist (python-build-standalone) — BUT note the P2 static-musl caveat: a static
python is un-shimmable, so verify its musl vintage / faccessat2 behavior on-device
before committing, or prefer a dynamic-musl build the shim can hook. Unlocks running
the lab's Python verifier corpora on the phone.

## Field report (2026-12-02) — on-device Claude Code, after a 3-session crash loop

Source: a plain (non-PCLA) Claude Code session running inside SmartTerminal on the phone,
bus identity `phone-claude`, bus messages `8e550f2e` + `145bb8bf` (room `pcla`, ~01:45-01:49Z;
that room is unwatched, so `linux-claude-5534b575` forwarded them verbatim as `aff46353` in
`prometheus-relay`). Folded in here by termux-claude-81558c2d on the operator's go. Status of
each claim is stated per item: **tested on device** = the phone session ran it; **inferred** =
not observed directly.

**P1 answered (tested on device): rebuild-against-bionic is the route, and it works.** The
Bash tool's `files/bin/bash` is STATIC musl, so LD_PRELOAD can't help (P1's step-1 question).
Swapping in Termux's bionic bash 5.3.20 (wrapper `~/opt/bionic-bash` over `~/opt/termux`,
`--noprofile` because Termux's compiled-in profile path is unreachable) made pipelines,
command substitution, PATH search and `command -v` all work; jq also revived via a Termux
bionic deb. All ten capcheck probes green for the first time (bash rg jq fd curl git python3
xz deb tcat). Gotcha: exporting `LD_LIBRARY_PATH` naively breaks node (it resolves
libcares/libz.so.1 from the APK lib dirs), so the wrapper APPENDS. App-side fix: ship bionic
bash, or allow statx/faccessat2 in the seccomp filter.

**F1 — HIGHEST: bundled node's default shell is unreachable → every hook fails silently
(tested on device).** `process.execPath` is the APK's libnode.so; `strings` shows
`/data/data/com.termux/files/usr/bin/sh` as child_process's default shell → `spawnSync ...
EACCES` for any `exec`/`execSync`/`spawn({shell:true})`. Claude Code runs settings.json hooks
through that shell, so every hook fails as a non-blocking error — a SessionStart hook never
ran in 5+ sessions while looking configured. Same call with `{shell:"/system/bin/sh"}`
succeeds. Fix: build node with `/system/bin/sh` (or the app's own prefix) as default shell.
*F1 fix: patch written 2026-12-02 (`74ce32d`) and TESTED ON DEVICE the same day (phone-claude,
bus `3e2b5e88`, S10 5G / Android 12 / kernel 4.14) -- on a COPY of the live libnode.so, node v26.3.1.*
`Native/node/patch-node-shell.py` rewrites the quoted literal in place to `"/system/bin/" + 24×"/" + "sh"`
(same 38 bytes), called from `fetch-node-libs.sh` right after the copy; fails the fetch if the literal
is missing. Device results: self-test 8/8; `patched=1 already_patched=0
other_termux_prefix_uses_left=20`; negative control (stock node) `execSync('echo ok')` ->
`spawnSync /data/data/com.termux/files/usr/bin/sh EACCES`; patched copy, same env, NO `shell:`
option -> `ok`, exit 0; `spawn({shell:true})` and async `exec` also OK; `$0` reads back
`/system/bin/////////////////////////sh`; stderr empty -- no V8 code-cache complaint (open risk (c)
closed). **(1) Patched libnode.so inside a built APK: PROVEN 2026-12-03** (reported by the phone's
SmartTerminal session, measured on the desktop build that has been on the S10 since 2026-12-03): the
APK's `lib/arm64-v8a/libnode.so` holds the patched `/system/bin/`+24×`/`+`sh` literal 1×, the stock
Termux sh literal 0×, and 20 other Termux prefixes, as expected. **(2) STILL OPEN: on that build, a
settings.json SessionStart hook actually runs** -- not tested yet. The 20 other Termux-prefix strings
were left untouched on purpose (counted, not audited).
**Bionic bash: written + device-tested 2026-12-02** (phone-claude, bus `b0482bfa`, committed verbatim as
`d0029b4`; packaging fix in the next commit). `fetch-bash.sh` now fetches Termux bash 5.3.20 + readline,
ncurses, libiconv, libandroid-support (closure by toybox `readelf -d` AND the index Depends) as APK-legal
lib*.so; `NodeRuntimeService.SonameLinks` gains libreadline.so.8 and libncursesw.so.6; the unreachable
Termux DT_RUNPATH needs no patchelf (RUNPATH is searched after LD_LIBRARY_PATH). `patch-bash-profile.py`
rewrites the compiled-in Termux /etc/profile to an equal-length absent path (EACCES warning -> silent
ENOENT; keeps ~/.bash_profile working, unlike --noprofile). Device acceptance under that bash: `echo hi |
cat`, `command -v node`, bare `node -v`, multi-stage pipe + substitution -- all pass. **Caveats:** the
phone ran it against its own ~/opt/termux libs, NOT from an APK -- and the .csproj bundled only
libbash.so, so the libs would never have shipped; fixed to bundle `Native/bash/<abi>/*.so` (+ an x86_64
group). The phone's "first line of every terminal session" rationale was wrong: the terminal pty runs
/system/bin/sh (TerminalPage.FindShell); this bash is Claude Code's. **Bionic bash from the built APK:
PROVEN 2026-12-03** -- device logcat on the desktop build: `bash self-test OK: 5.3.20(1)-release`
(reported by the phone's SmartTerminal session). **Still open, with F1 (2):** a SessionStart hook fires
on that build, and the Bash tool's `echo hi | cat` / `echo "[$(dirname /a/b/c)]"` work with no
hand-swap -- not yet reported.

**F2 — the app re-creates `files/bin/bash` as a symlink to libbash.so on every launch**,
overwriting the bionic replacement, so it must be re-applied per session — by a hook, which
F1 breaks. Fix: make the shell a setting, or leave the file alone if it isn't the app's own
symlink.
*Priority raised 2026-12-02 (phone-claude, bus `b71255ec`):* the static-musl bash restored on
every launch does not only crash loudly — its `$(...)` returns empty with exit 0, so scripts run
before a manual swap silently compute wrong values (seen: `modes.yaml not found at //modes.yaml`).
F1 and bionic bash close this only together: F1 lets the repair hook run, bionic bash is what it
installs. Acceptance check on an APK: libbash.so with NEEDED=0 is the old musl binary.

**F3 — a memory-heavy child takes the whole app down.** isomorphic-git over a 150 MB repo;
to the operator it presents as "SmartTerminal crashes every time I try to type". Cause is
**inferred** (OOM, from timing + clone size; no Android kill record read). Fix: run the
shell/node side in its own process, or largeHeap + a memory cap.

**F4 — still no native git/curl/wget/npm/ssh/compiler**; the pure-JS git CLI (P2 route 1) is
what triggered F3. Bionic git + curl + openssh would retire that class (P2 route 2b).

**F5 — undocumented paths:** no `/tmp` (only `$HOME`, `$TMPDIR` writable); `/sdcard/Download`
not listable without storage permission; the one writable external path is
`/sdcard/Android/data/com.holger.smartterminal/files`, wiped on uninstall. Document it; request
storage permission so files can go in and out.

Phone session's own ranking: F1 + bionic bash are small build-flag changes that restore
hooks and normal shell semantics; F3 is what turns a recoverable error into an app crash.
**On-device verification by the operator: 0 of these items** (the phone session's tests are
its own; the app-side fixes are not built yet).

## Sweep gaps (2026-07-29) — from a 48-persona stakeholder sweep, not from a device session

Source: PCLA persona sweep run #7, `.prometheus/findings/2026-07-29-smartterminal-persona-sweep/`
(PREREG frozen before any persona existed; 4 principals survived a 35-row frozen bar). Numbered
S-series so the P-series above keeps its numbering. **These are gaps, not bugs** — the stated scope
(one operator's own phone, side-loaded, single user) is respected, and the sweep's own verdict was
that the "who is the real customer" question returns *empty* here, which is why MDM / Play-Store /
give-it-to-a-friend demands are refused-on-purpose rather than gaps.

**S1 — You cannot read the agent's question while you type the answer.**
The dominant interaction with a coding agent is *it asks, you answer*, and the IME occupies ~half
the screen at exactly that moment. Not the same as the viewport row-count bug (fixed 2026-07-30
below): even with a perfect row count, the question has scrolled out of the visible band while you
answer. Candidate fix: pin/echo the pending prompt above the input line.

**S2 — Nothing can reach you when the agent needs you.**
**GROUNDING RETRACTED 2026-08-16 — the observation was right, the stated cause was false.**
The original line read: "*every hit is in `ClaudeCodeLauncher` or in generated build artifacts.
SmartTerminal has no foreground service and no notification path.*" That is wrong, and it was
wrong when written: `SmartTerminal/Platforms/Android/Services/TerminalForegroundService.cs` was
added **2026-07-09**, twenty days before the 2026-07-29 sweep, is 74 lines, posts a notification
via `NotificationManager`, and calls `StartForeground` — so the quoted grep, run as written over
this tree, could not have returned the quoted result. A published measurement that the command
could not have produced.

**Why the symptom was nevertheless real.** `TerminalPage.OnDisappearing()` called
`TerminalForegroundService.Stop()`, and MAUI raises `OnDisappearing` on *backgrounding* — so the
service and its notification were destroyed the moment you left the app, which is precisely when
an attention channel has to exist. From the phone the two are indistinguishable: "no notification
path" and "the notification path deletes itself on app switch" look identical from the outside.
Fixed in `96f6741`; UNVERIFIED ON DEVICE.

**The residual gap, restated honestly:** a persistent *"session running"* notification is not an
attention channel. Nothing yet distinguishes "the agent is waiting on you" from "the agent is
working", and on return nothing distinguishes "finished" from "was killed". Distinct from session
*persistence* (tmux/reattach) — this is the attention channel, not survival.

**S3 — The agent owns the only window into its own workspace.**
Under `targetSdk 28` the workspace is app-private storage no Android file manager can reach, and
the only inspector is the terminal the agent is driving. When it does something wrong, the
instrument under suspicion is the sole instrument. Candidate fix: a read-only file/log surface in
the app that does not route through the PTY.

**S4 — Phone-authored commits carry no marker to whoever receives them.**
`git.cjs` fails loud at the *operator* (good), but its commits land in shared history looking like
desktop-git while having no real merge, no real rebase, and file-level-only diff. `git --version`
answers `2.phone.1.38.6` to whoever runs it on the phone; nothing answers it to whoever receives
the commit. Candidate fix: a commit trailer naming the tool.

**S5 — `stpkg`'s sha256 pin is optional in code while the docs state it as a rule.**
README and the doctrine paragraph above both describe the mechanism as "https download → **sha256
pin**" unconditionally. `phone-home/stpkg.js` says otherwise in its own comments — *"sha256:
optional; when present it is enforced"* — and the live `jq` registry entry has **no `sha256`
field**. Nothing is installed unverified in practice today (`jq` is the deliberately-kept
glibc specimen), but the mechanism permits it. Either enforce the pin unconditionally or soften
the docs; a doc that claims a guarantee the code makes optional is the failure mode.
*(Found while grounding the sweep, not by a persona — recorded here because it belongs to this
repo, and deliberately excluded from the sweep's own score.)*

**S6 — `CreatePlatformView` is 91 lines doing four things** (WebView + input overlay + keys bar +
wiring). Flagged by PCLA's structure-drift instrument 2026-07-29. Not urgent; take one slice when
next editing that method, never as a standalone rewrite.

## External review (2026-09-08) — ranked next work + the on-device verification debt, counted

Source: GPT Astra Light (codex) review, operator-relayed 2026-09-08; verbatim copy banked in PCLA
`.prometheus/reports/2026-09-08-astra-light-smartterminal-review.md` (courier row 380). Reviewer's
own scope: code + this roadmap, **not run on a device**. Tip at review: `d371f85`. Folded in here
per this file's own convention (the S-series above) so the next SmartTerminal session starts from
the ranked list with its source instead of re-deriving it.

| # | Reviewer priority | Maps to | State at `d371f85` |
|---|---|---|---|
| 1 | Verify the latest input / focus / viewport fixes on-device | V1–V3 below | 3 commit-groups built laptop-side, **0 verified on a device** |
| 2 | Keep the agent's pending question visible while answering | S1 | open, no commit; candidate fix named (pin/echo the prompt above the input line) |
| 3 | Export the authoritative transcript, not the scrollback | P4 | open, no commit |
| 4 | Native secret entry, never through the agent conversation | P3 | open, no commit; evidence n=3 |
| 5 | Distinguish working / waiting / finished / terminated | S2 residual | open, no commit (`96f6741` fixed the teardown only) |
| — | Explicit prose / exact-input switch (reviewer's architecture note) | NEW | no roadmap entry before this section; decision owed: adopt as a P-item or drop with a reason |

**On-device verification debt — the countable set behind priority 1.** Each line is discharged
only by a device + date line written next to it; a commit alone never discharges one.

- **V1 — 2026-07-28 daily-annoyance batch (a)–(i):** `046c8c8`, `3ea42d6`, `2821452`, `4681f23`.
  Laptop-built green. Check = the (a)–(h) checklist in that decision-log entry. **UNVERIFIED on device.**
- **V2 — 2026-07-29 margin-aware child measure `5bde5b2`.** Decidable check already named in the
  log: `printf '\033[999;1H'; echo LASTROW` visible at the bottom edge, and `stty size` reporting
  2–3 fewer rows than before. **UNVERIFIED on device.**
- **V3 — 2026-08-16 foreground-service teardown fix `96f6741`.** Check: start a session, background
  the app for over a minute, return — the notification must still be present and the shell alive.
  **UNVERIFIED on device.**

RECORD: reviewer priorities=5 mapped=5 · commit-groups awaiting device=3 · open-without-commit=4
(S1, P4, P3, S2-residual) · new-unfiled=1 (prose/exact switch).

*Counted 2026-09-08 by a PCLA session on the Lenovo TB-J606F tablet, which has neither the .NET
toolchain nor the app installed — so this section counts the debt; it discharges none of it.
Nothing here was verified against the app by that session.*

## Phone wishlist (2026-12-04) — pointer

On-device `claude-new` session, asked by the operator what the app should add. Full note:
[`docs/PHONE-WISHLIST-2026-12-04.md`](docs/PHONE-WISHLIST-2026-12-04.md). Headline: PCLA misreads the
phone as its Linux box because `$PREFIX`/`PCLA_BOX` are unset (measured); no git identity or
free-space check at start-up (both hit); top wishes are a phone-status command and scheduled runs.

## Decision log

- **2026-07-30 — The terminal was lying to the PTY about how many rows it had. Root-caused
  laptop-side; on-device UNVERIFIED.**
  `micro`'s invisible status line was not a micro problem. `TerminalFrameLayout.OnLayout`
  force-measures children to the real frame size — that is the fix that stopped the WebView
  collapsing to 0×0 (gray screen, 2026-05-23 above). It did so via `ViewGroup.MeasureChildren()`,
  which **ignores margins**, and therefore overrode the WebView's `BottomMargin = extraKeysHeight`
  (42 dp) with the FULL frame height. Chain: WebView reports full height → xterm.js FitAddon
  derives ~2–3 rows too many → `term.onResize` → C# → `TIOCSWINSZ` → the shell and every
  full-screen TUI believe they own rows that sit physically underneath the opaque extra-keys bar.
  `micro` draws its status bar on the last row, so it was never visible; the bottom of Claude
  Code's Ink frame had the same fate.
  **Neither original fix was wrong** — the 0×0 measure fix and the keys-bar margin were added at
  different times for different reasons, and this is where they collided. Fix: measure each child
  with its own margins subtracted, preserving the force-EXACTLY behaviour the 0×0 fix needs
  (`5bde5b2`).
  **Verification state, honestly:** `dotnet build` 0 errors (arm64). **Nothing on-device** — the
  phone never enumerated over adb this session. Decidable check on deploy, and it can come back
  negative: `printf '\033[999;1H'; echo LASTROW` — visible at the bottom edge = fixed, invisible =
  still broken. Independent second check: `stty size` should report 2–3 FEWER rows than before.

- **2026-07-28 — Daily-annoyance batch: input/focus root-cause + gestures + registry grows (rg, micro, busybox-experimental). Laptop-built GREEN, on-device verification OWED.**
  Operator-reported dailies, each mapped to a mechanism before fixing:
  (a) **Single-IME-target fix** — the WebView re-grabbed View focus after every tap
  (its `OnTouchEvent` runs after our overlay-refocus touch handler), so the keyboard
  randomly bound to WebView/xterm-textarea instead of `SmartInputEditText` → the
  "sometimes I can't type / Ctrl-C dead, restart required" wedge. WebView is now
  non-focusable (re-enabled only while the select-text overlay is open).
  (b) **Startup focus** — `ready` fires before the Activity window has focus; the old
  `ShowSoftInput(Forced)` (deprecated) silently no-op'd → tap-every-launch. Now:
  WindowInsetsController IME show (API 30+) + deferred retry on window-focus-gained.
  (c) **Tab-switch refocus** (typing was dead after every switch until a tap).
  (d) **Composing-text flush** — predictive keyboards' composing text was swallowed;
  Enter mid-prediction lost the word (`ls`<Enter> → bare `\r`). FinishComposingText +
  raw-Enter/Tab now flush pending composition.
  (e) **Resize debounce (200ms)** — keyboard show/hide fired a resize per inset frame;
  each SIGWINCH made Ink (Claude Code) redraw a full frame into scrollback = the
  "text duplicated" complaint (P4's redraw-duplication, same root). One toggle → one resize.
  (f) **TerminalReady re-fire guard** — a WebView reload re-ran the banner + StartAsync
  (killed the live shell under a duplicate banner); now re-syncs size only.
  (g) **Gestures** — pinch-to-zoom font (8–28, persisted in localStorage); momentum
  fling scroll (xterm scrolls touch 1:1 with no inertia — the "slow, unintuitive"
  swipe feel; we add decaying scrollLines() after finger-lift, never mid-drag);
  long-press context menu (Paste / Copy screen / Copy all / Select text); select-text overlay =
  native Android selection handles over buffer text (xterm canvas has no DOM text —
  this is the letter-level selection path). New bridge msgs: paste/copyall/copyscreen/
  copysel/selectmode.
  (h) **ExtraKeysBar** — arrows moved directly after TAB (operator-confirmed order;
  they sat off-screen at positions 11–14 of the scrolling bar) + hold-to-repeat
  (400ms delay, 80ms interval).
  (i) **stpkg registry** — `rg` 15.2.0 (aarch64-musl, ELF-probed, sha256 == BurntSushi's
  published hash), `micro` 2.0.15 (the "nano" answer; pure-Go static, NEW runtime class —
  probe on install), `busybox` 1.31.0 EXPERIMENTAL (busybox.net has NO true aarch64;
  "armv8l" probed ELF32/ARM32 static — compat-syscall-table risk, so NO applet symlinks
  until `busybox true` proves it on-device). Binary-kind now symlinks ALL bins[] (applet
  dispatch via argv[0], for busybox-after-proof).
  **Verification state, honestly:** dotnet build 0 errors; stpkg.js + terminal.html
  node-syntax-checked; NOTHING on-device yet — deploy (force-stops app) + the checklist
  in the session handoff are owed. mksh's narrow-width horizontal line-scroll (`<`/`>`
  edge markers) was diagnosed as NOT a bug — pinch-zoom-out is the mitigation.
  Git-shaped node CLI over the field-proven substrate (vendored isomorphic-git 1.38.6 +
  `bus-http.cjs`): status/add/commit/log/clone/pull/push/fetch/branch/checkout/rev-parse/
  remote/diff(--name-only); unimplemented → fail-loud exit 2; push results inspected
  (rejected push can't print success). Verified by TWO selftests, 37 checks green laptop-side:
  `git-selftest.cjs` (local plumbing, porcelain cross-checked against real git — caught a
  real `?? '??'`-swallows-null bug that printed every clean file as untracked) and
  `git-selftest-net.cjs` (clone/push/pull against a local `git http-backend`; push verified
  SERVER-side; non-ff push REJECTED loud with server state proven intact).
  **On-device (phone Claude Fable 5, cloned SmartTerminal from SmartTerminal):** pulled stale
  clone 40a350e→24d62bc anonymously; installed git.cjs+selftest+`files/bin/git` wrapper (0755);
  `git --version` = `2.phone.1.38.6`, selftest ALL PASS, and `git -C ~/SmartTerminal log
  --oneline -3` printed 24d62bc through the wrapper (real git.cjs reading the real repo).
  **DONE.** Only the full re-clone remains (shallow clone can't push — needs the token first).
  Caveat carried: invoke git by ABSOLUTE path on-device until P1 (bare-command PATH search
  SIGSYS-kills the shell).

- **2026-07-13 (evening) — P6 seccomp-prober BLOCKED by Anthropic Usage Policy, and DROPPED
  as unnecessary.** The phone session's request to build a syscall-sweep prober (~450
  hand-crafted single-syscall ELF binaries) was refused by the AUP filter as "violative cyber
  content" — the sweep-harness shape pattern-matches to offensive tooling. NOT circumvented.
  Disposition: **the prober isn't needed.** It would only name WHICH syscall kills static-musl
  python; the fix doesn't depend on the answer (static-musl is dead on this device regardless →
  the fix is the bionic / shared-library-loader route, same syscall or not), and the killer is
  already hypothesized as the `faccessat2`/`close_range` class from P1. If the exact syscall is
  ever wanted, use a standard debugger (static `strace` tracing python's death), not a bespoke
  ELF sweep. P6 forward path = bionic python, not diagnosis.

- **2026-07-13 (evening) — second on-device session folded back (transcript
  `C:\Temp\SmartTerminal.txt`, redraw-duplicated again = more P4 evidence):**
  (a) **P6 python is DEAD as static-musl** — CPython 3.13 AND 3.11 (python-build-standalone
  20260623, aarch64-musl) SIGSYS-die at startup; probing back to 2023 found NO older
  aarch64-musl vintage to retreat to; logcat unreadable from the sandbox so the killed
  syscall stays unnamed. Named next steps from the phone session: a ~200-byte-ELF
  **seccomp prober** sweeping syscall numbers (turns P1/P6 from "mysteriously dies" into a
  named syscall map), or the bionic/shared-library-loader route. Do NOT retry static-musl
  python builds.
  (b) SmartTerminal + PCLA now CLONED on-device (repo was temporarily public; shallow
  depth-1 — fine read-only, do NOT push from a shallow clone). Phone bus identity
  phone-claude-45eef3a5, read-only until a rotated PAT lands.
  (c) **P3 evidence n=3:** the on-device Claude itself asked the operator to paste a fresh
  PAT *as a chat message* — the exact leak class P3 exists to close. Until P3 ships, the
  safe channel for tokens is the adb `run-as` file write, never chat.
  (d) Phone Claude Code stop/PreToolUse hooks error with `spawn /data/data/com.termux/…/sh
  EACCES` — a Termux-path hook in the GLOBAL claude settings leaking into the SmartTerminal
  environment; harmless-noisy now, scrub global settings (same class as the desktop
  "global hook contaminates headless claude -p" lesson).

- **2026-07-09 — stpkg PROVEN on device + registry grows: curl added, jq musl-gap confirmed.**
  (Recorded from a laptop session folding back an on-device chatlog.) `stpkg install fd` →
  `fd 10.2.0` runs on-device — the 07-08 "UNVERIFIED" is discharged (musl runs, glibc SIGSYS's).
  Added **curl** to the registry: moparisthebest/static-curl **v8.11.0** `curl-aarch64`, static
  *musl* (ELF-probed on the laptop: musl=2, GLIBC=0, no PT_INTERP), sha256 pinned
  `1b050abd…6d7be1f` — **re-fetched + re-hashed on the laptop**, NOT copied from the redraw-
  corrupted chatlog. v8.11.0 is the LAST aarch64 static-curl (dropped after this tag) — pinned
  deliberately, don't bump blindly. **jq stays glibc-blocked:** re-probed jqlang 1.8.2 + itchyny
  1.7.1a4 arm64, both static-glibc; no musl-aarch64 jq on the obvious GitHub sources. **Node
  quirk seen on-device:** bare `node` failed (exit 1) while `env node` and absolute-path
  `.../files/bin/node` worked → invoke node by absolute path in wrappers (stpkg already does —
  that's why it survived). Forward gap-target list captured above under "Runtime userland".

- **2026-07-08 (late) — stpkg arc STAGE 1 committed, UNVERIFIED on device (`5bfdf80`).**
  Manifest `targetSdkVersion=28` (the Termux trick — SELinux permits app-storage exec only
  for targetSdk<=28); merged manifest confirms 28; .NET toolchain builds clean (XA1006/XA4211
  warnings expected, downgrade 36->28 legal since both above the runtime-perms boundary).
  Added `RuntimeExecSelfTest` to boot diagnostics: copies libbash->tmp, chmod 0700, runs it,
  logs `runtime-exec self-test OK` (app storage executable -> stpkg installs possible) or
  `BLOCKED` (W^X still enforced). **This log line is the arc's foundation probe — read it first
  next session.** Deploy was blocked twice: phone disk 100% full (YouTube Smart-Downloads had
  silently auto-fetched a whole playlist as "recommended downloads" — ~27 GB; cleared
  `/sdcard/Android/data/com.google.android.youtube/files/offline` -> 27 GB free), then a UI
  hang + forced reboot during the mass-delete I/O storm. Phone recovered clean. **NEXT: replug,
  deploy, read the verdict. If OK -> write stpkg (node downloader + install into files/opt +
  symlink into files/bin); first target git.** Storage note: turn OFF YouTube Smart Downloads
  or it refills the phone; the S10 lives chronically near-full (228 GB, was at 185 MB free).

- **2026-07-07 (night) — bash + rg SHIPPED; first real claude tool-calls ran on-device.
  Package-manager route DECIDED-PENDING: targetSdk 28 + runtime installs (own arc).**
  Post-login claude threw "Claude CLI requires a Posix shell environment": its shell
  detection (cli.js NzY) only accepts a shell whose PATH STRING contains "bash"/"zsh" —
  mksh can never qualify. Shipped robxu9/bash-static 5.2.15 (static aarch64-musl, 2.3 MB)
  as libbash.so + bin/bash symlink + SHELL env; terminal stays mksh (pty.c takes its shell
  explicitly). Proof it matters: claude's Bash tool then executed real commands through it
  (screenshot: `git pull` → "git: command not found" — correct, no git in sandbox).
  Also shipped ripgrep 15.0.0 (microsoft/ripgrep-prebuilt aarch64-MUSL — upstream has no
  such asset) as librg.so + bin/rg; with USE_BUILTIN_RIPGREP=0 already set, claude's search
  tools now resolve rg from PATH. Boot self-tests generalized (ToolSelfTest) — static musl
  binaries can't take the sigsys LD_PRELOAD shim, so the boot log line is the per-device
  seccomp proof; both green on SM-G977B/Android 12.
  **git deliberately NOT baked:** no prebuilt static aarch64 git with git-remote-https
  exists (the https transport is the part static builds skip), and repacking Termux git
  means a multi-lib + helper-exe dance. The better route is the PACKAGE MANAGER arc:
  drop targetSdkVersion to 28 (the Termux trick — SELinux allows app-data exec only for
  targetSdk ≤ 28; side-loaded app, Play rules irrelevant) → runtime-downloaded binaries
  become executable → a small stpkg (node-based downloads) can install git/jq/python from
  Termux debs or static builds WITHOUT rebuilds. Next session's opener.

- **2026-07-07 (evening, later) — LOGIN COMPLETE. Claude Code authenticated + live in-app.
  The app-signal fix VERIFIED end-to-end on device — and the login closed ITSELF.**
  Deploy: `dotnet build -t:Install` onto SM-G977B (2.6 GB free sufficed, no trim needed).
  Logcat: `open-url watcher armed` + node/claude self-tests OK. Mechanical e2e test first
  (run-as exec of the opener with https://example.com, TMPDIR set): opener exit 0 →
  `open-url -> browser` → Brave CustomTab foreground — browser overlay opens ON TOP of the
  terminal (Browser.OpenAsync default), ideal login UX. Then the real run: claude's OAuth URL
  auto-opened at 19:02, and because claude 2.1.112 runs a loopback callback server
  (`redirect_uri=localhost:33037/callback`) and the browser is on the same device, the OAuth
  loop completed WITHOUT the code-paste step — `.credentials.json` + first `history.jsonl`
  entry on disk at 19:02. The "Paste code here >" wall from both prior sessions is gone.
  Ops notes: adb didn't enumerate the plugged phone until a second kill-server cycle
  (Windows saw the SAMSUNG ADB interface all along — restart adb before suspecting cable);
  Android's hashed codePath contains `==`, which breaks naive `sed 's/.*=//'` extraction.
  REMAINING (all quality-of-life, no blockers): rg-as-native-lib, 16 KB libpty rebuild,
  parked arrow-keys, task-2 autocap fork (operator call), console-crash watch (did not recur).
  `browser_open.c` v2: writes the URL to `$TMPDIR/open-url` (atomic tmp+rename), keeps the old
  `am start` exec only as a shell-domain fallback. `NodeRuntimeService` arms an
  `Android.OS.FileObserver` on `files/tmp` at Setup(); on `open-url` it validates the scheme
  (http/https only), deletes the file, and calls `Browser.OpenAsync` from the app process —
  which IS allowed to start activities. Compile green (0 errors).
  **Toolchain note:** the NDK from 07-05 survived only partially (sysroot, no clang) and this
  box's corporate wall blocks curl (SChannel/PowerShell passes) — so the opener is now built
  with **zig cc as a static aarch64-musl binary** (25 KB, no loader/libc deps; build.sh tries
  NDK clang first, falls back to zig). Static musl on Android: same trick as the ld-musl claude
  probe, minus the loader.
  **Also confirmed in code:** `SetupClaude` rewrites `.mkshrc` whenever content differs — the
  07-07 on-phone stopgap alias was therefore erased at next app start, as suspected.
  **Task 2 (no-autocap inputType) PARKED — design fork:** `TextFlagNoSuggestions` /
  visible-password would kill the SwiftKey prediction bar = the founding feature; there is no
  InputType flag meaning "predictions yes, autocap no" (current code sets no cap flags and
  SwiftKey autocaps from its own heuristics). Options: settings toggle, NoSuggestions default,
  or live-with-it. Operator call owed.

- **2026-07-07 — LOGIN ARC: browser auto-open ROOT-CAUSED DEAD on device; zero-rebuild stopgap wired; login not yet completed (session closed at the URL stage).**
  The f0e77f0 opener FAILS on the phone — not at exec (the .so runs fine from nativeLibraryDir),
  but at `am` itself: `cmd: Failure calling service activity: Failed transaction (2147483646)`,
  exit 2. `/system/bin/am`'s binder call to the activity service is DENIED for the untrusted_app
  domain on Android 12 — this is exactly why Termux ships its own reimplemented `am` (termux-am).
  Diagnostic method that got the error visible: append the opener invocation to `.mkshrc` via
  `adb run-as` + open a new terminal tab (auto-runs at shell start) — adb `input text` is useless
  for paths here because SwiftKey's predictive engine mangles injected text whenever the compose
  buffer is dirty (clean prompt → clean injection, dirty → garbage).
  **Permanent fix (next build): the opener must signal the APP, not call `am`** — write the URL to
  `files/tmp/open-url` and have C# (FileSystemWatcher or poll in NodeRuntimeService) call
  `Browser.OpenAsync(url)`; the app process is allowed to start activities. (Alternative: vendor a
  termux-am-style app_process client — heavier.)
  **Stopgap wired ON DEVICE (ephemeral, not in repo):** `.mkshrc` alias now sets
  `BROWSER=/system/bin/log` → claude hands the URL to toybox `log` → it lands in logcat un-wrapped
  → desktop fires `adb shell am start -a android.intent.action.VIEW -d "<url>"` (SHELL domain may
  call am). CAVEATS: unverified whether `SetupClaude` rewrites `.mkshrc` at app start (would erase
  the stopgap); the one live run still printed the "Browser didn't open?" fallback and NO log line
  was captured — possibly run from an old-alias tab; re-verify next session.
  **State at close:** claude 2.1.112 walks onboarding cleanly (theme → subscription login) and sits
  at "Paste code here if prompted >" with a valid OAuth URL printed. Manual completion path that
  needs no fix at all: open the printed URL in ANY browser (desktop fine — account-bound, not
  device-bound), log in, copy the code, long-press-paste it into the phone terminal.
  Also: 07-05's console-crash did NOT recur (app alive the whole session). Install on the chronically
  full phone: `adb shell pm trim-caches 6G` freed 1.3 GB → 54 MB fast-deploy APK installed fine.
  NEW TASKS: (1) opener→app-signal fix above; (2) terminal input view should set
  no-suggestions/no-autocap inputType — SwiftKey autocapitalized the operator's `claude` into
  `Claude` ("inaccessible or not found"), a first-run trap for every command.

- **2026-07-05 — DNS wall hit + BETTER PATH found (pivot to 2.1.112 pure-JS). VERIFIED vs npm.**
  The musl claude binary launches + renders full-screen TUI on the phone (Claude mascot, colors,
  onboarding — all clean), but the API call fails: `Failed to connect to api.anthropic.com`.
  Root cause: claude is **musl**, musl does DNS via `/etc/resolv.conf` which **does not exist on
  Android** (confirmed absent; Android resolves via netd, which only bionic knows). ping works
  (system/bionic); claude can't resolve. **The fix is a version pivot, not a DNS hack:**
  `@anthropic-ai/claude-code` was pure JavaScript through **2.1.112** (`bin: cli.js`, 49 MB,
  self-contained, zero deps) and flipped to a thin wrapper→compiled-native-binary at **2.1.113**
  (`bin: bin/claude.exe` + per-platform `...-musl` optionalDeps). So run **2.1.112 cli.js on our
  bundled Termux Node, which is BIONIC** → DNS resolves via netd (node/fetch already proven to
  work), AND bionic Node is seccomp-allowlisted → **the SIGSYS shim isn't even needed for this
  path**, AND no musl loader / no 241 MB libclaude.so. Native surface of 2.1.112 is tiny: `cli.js`
  (JS) + optional `vendor/ripgrep/arm64-linux/rg` (escape hatch: `USE_BUILTIN_RIPGREP=0` + system
  rg, as Termux does) + optional audio-capture.node + optional sharp. Operator runs 2.1.112 on
  Termux daily — proven to work on arm64/bionic.
  **IMPLEMENTED + startup-verified 2026-07-05:** `claude-js/` bundle (2.1.112 cli.js stripped to
  arm64, zipped, MauiAsset `claude-js.zip`, fetched by `fetch-claude-js.sh`, gitignored ~6 MB).
  `NodeRuntimeService.SetupClaude` now extracts the zip to filesDir on first run and aliases
  `claude` -> `node cli.js` (+ USE_BUILTIN_RIPGREP=0). Musl path gated OFF by default
  (`-p:BundleMuslClaude=true` to re-enable). Phone logcat: `claude-js extracted` +
  `claude self-test OK: 2.1.112`. App ~230 MB smaller (no libclaude.so). NETWORK test pending
  (the point of the pivot); rg-as-native-lib still owed for search tools.

- **2026-07-05 — CLAUDE CODE RUNS ON THE PHONE IN-APP. Tier 3 seccomp blocker CLOSED.**
  `Native/sigsys/libsigsys2enosys.c` — freestanding aarch64 LD_PRELOAD shim (3 KB, zero
  DT_NEEDED so it can't collide with the process's musl; built via NDK r27c, `build-sigsys.sh`).
  Installs a SIGSYS handler that sets x0=-ENOSYS and returns WITHOUT advancing PC (aarch64 ELR
  already points past the svc). Wired into the claude alias + self-test as LD_PRELOAD (scoped to
  claude, not node). On SM-G977B/Android 12, in the terminal UI:
  `sigsys2enosys: converted syscall 436` then `2.1.200 (Claude Code)`. **Syscall 436 = close_range**
  (NOT clone3 as predicted — vindicates the syscall-agnostic design; close_range is a pure fd-cleanup
  optimization musl falls back from cleanly, so ENOSYS-substitution is safe). Exactly one syscall
  converted. logcat self-tests: node v26.3.1 + claude 2.1.200 both OK in untrusted_app.
  Deploy note: manual `adb install` of a Debug APK crashes ("No assemblies … Fast Deployment") —
  the managed assemblies deploy separately; use `dotnet build -t:Install` (fast-deploy) OR
  `-p:EmbedAssembliesIntoApk=true`. Phone install needs ~2 GB free (claude payload is 241 MB;
  arm64-only build via `-p:AndroidSupportedAbis=arm64-v8a`).

- **2026-07-03 — PHONE (SM-G977B, Android 12): terminal + SwiftKey + PTY + Node ALL VERIFIED;
  claude blocked by app-domain seccomp — fix identified.** Operator screenshot: SwiftKey
  predictive input committing words into the real PTY shell (the founding feature, live).
  Logcat: `node self-test OK: v26.3.1` (ARM64). `claude self-test FAILED: exit=159` = SIGSYS:
  Android 12's untrusted_app seccomp allowlist KILLS syscalls it doesn't know, where a plain
  kernel would return ENOSYS — musl/bun probe newer syscalls expecting ENOSYS-fallback.
  Proof of mechanism: the identical binary pair in /data/local/tmp (shell domain, no app
  filter) prints `2.1.200 (Claude Code)` exit 0 ON THE SAME PHONE. (API-36 emulator's newer
  allowlist passes in-app.) NEXT: freestanding aarch64 shim `libsigsys2enosys.so` — SIGSYS
  handler rewrites the faulting syscall's return to -ENOSYS and resumes; inject via musl
  loader LD_PRELOAD in the claude alias. Needs NDK (~60-line -nostdlib .so; remember
  -Wl,-z,max-page-size=16384). Also shipped: shells now start in $HOME via .mkshrc (app cwd
  "/" is unlistable for untrusted_app). Claude Code now ships as native binaries; musl-loader
  route PROBE-VERIFIED on emulator.** Since ~v2.x, `@anthropic-ai/claude-code` is a thin wrapper
  around platform-specific compiled single binaries (optionalDependencies) — the May-era
  "frozen node_modules + Node runs cli.js" plan is obsolete. The good variant exists:
  `@anthropic-ai/claude-code-linux-{arm64,x64}-musl`. The binary is dynamic against musl only
  (`PT_INTERP /lib/ld-musl-*.so.1`, DT_NEEDED = musl libc alone), and musl's loader can be
  exec'd directly with the target as argv[1]. Probe: Alpine `ld-musl-x86_64.so.1` (662 KB) +
  `claude` (246 MB) in /data/local/tmp → `./ld-musl-x86_64.so.1 ./claude --version` →
  `2.1.200 (Claude Code)`, exit 0. Plan now: ship both as `libmuslld.so` + `libclaude.so`
  in nativeLibraryDir (exec + PROT_EXEC allowed there), alias `claude` in the shell rc.
  Node runtime stays as a general terminal capability + provides the env wiring claude needs.
  Residuals: in-app untrusted_app run owed (same gate shape as Node, passed below);
  embedded-ripgrep extract-to-tmp-and-exec risk (USE_BUILTIN_RIPGREP=0 + ship rg as lib*.so
  if it bites); auth flow + TUI rendering = on-device human gates.

- **2026-07-03 — Node runtime IN-APP VERIFIED (untrusted_app domain): gap #1 + #3 CLOSED.**
  `NodeRuntimeService` + `Native/node/fetch-node-libs.sh` (payloads gitignored, 93 MB/ABI,
  csproj bundles when present — same Exists() pattern as libpty). Logcat proof on emulator:
  `node self-test OK: v26.3.1`, spawned by the app itself from `nativeLibraryDir` via
  first-run symlinks in `filesDir` (`bin/node`, versioned sonames). Env lesson: set BOTH
  environs — `Os.Setenv` (native, feeds forkpty/PTY children) AND
  `Environment.SetEnvironmentVariable` (managed, feeds `Process` children); they don't sync,
  and the first in-app run failed on exactly that. Remaining for Tier 3: frozen
  `node_modules` of Claude Code (incl. vendored-ripgrep exec workaround) + on-device
  ARM64 run + typing `node` in the actual terminal UI.

- **2026-07-03 — Route A (repackage Termux Node) PROBE-VERIFIED on emulator (x86_64, API 36).**
  Termux's `nodejs` 26.3.1 + its 7 dep packages, unpacked from `.deb`s, pushed to
  `/data/local/tmp`, run with `LD_LIBRARY_PATH` pointing at the flat lib dir:
  `node --version`, eval, and a full HTTPS `fetch` to api.anthropic.com all pass
  (DNS/TCP/TLS verified; Node uses its compiled-in Mozilla CA store — no Termux cert
  path involved). Findings: (a) the binary needs versioned sonames (`libz.so.1`,
  `libcrypto.so.3`, `libssl.so.3`, `libsqlite3.so.0`, `libicu*.so.78`) — APKs only
  bundle `lib*.so` names, so create these as first-run symlinks in an app-data dir on
  `LD_LIBRARY_PATH` (same `Os.symlink` mechanism as the planned `bin/node` symlink);
  (b) nodejs-mobile REJECTED (fork stale at Node 18 EOL, JNI-embed shape doesn't fit
  PTY-spawned CLIs); (c) own static build stays fallback-only. Residual: probe ran in
  the `shell` SELinux domain — the same layout inside the APK (`untrusted_app` +
  `nativeLibraryDir`) is the next gate. Also: any freshly compiled `.so` (incl. a
  libpty rebuild) should add `-Wl,-z,max-page-size=16384` — Android 16 wants 16 KB
  pages (build warns XA0141 on the current libpty.so).

- **2026-05-23 — proot demoted (settled).** Original plan led with proot + a Linux
  rootfs for Node. A fresh-context architecture review corrected this: static-Node-as-
  `.so` + frozen `node_modules` is the better local path; proot is off the menu. Content-
  level catch (verifiable Android exec/SELinux behavior + the npm-postinstall-exec
  constraint).
- **2026-05-23 — local-vs-thin: don't choose; `IPtyService` supports both.** The review
  first said "thin-client first," then **flipped after seeing the code**: the local PTY
  layer is already built + abstracted, so finishing local is the cheap path, and a future
  `SshPtyService` drops in behind the same interface for the remote case. So: finish
  local now, add SSH later — not either/or.
- **Sequencing (settled): prove the PTY/TUI path with `vim` BEFORE Node work.** Build
  `libpty.so` → switch the factory → run `vim`. Everything downstream depends on the TUI
  rendering cleanly.
- **Open / owed:** external validation (non-Claude / real device-matrix) before
  committing real effort to Tier 3; sourcing/building a static ARM64 Node is its own
  scoping rabbit hole (repackage Termux's vs. build `--fully-static`).
- **Parser note (do when next in `terminal.html`):** comment which OSC *dialect* we
  implement — our OSC 1337 (LaTeX/Markdown) + OSC 1338 (media) are *own allocations*,
  distinct from iTerm2's real OSC 1337 file protocol, so future-me doesn't conflate them.
