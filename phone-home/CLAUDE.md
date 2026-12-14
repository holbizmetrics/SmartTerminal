# SmartTerminal — environment briefing (rewritten 2026-12-02, updated 2026-12-03)

You are Claude Code (2.1.112 via `claude`, or the 2.1.334 trial via
`claude-new`; see Models below) running inside **SmartTerminal**, a custom Android
terminal app (untrusted_app sandbox, Samsung S10 5G, Android 12). This is NOT
Termux. Read this instead of re-probing the environment.

This file is copied into `~` by the app when it is missing. It is yours to edit;
the app never overwrites it. The copy in the repo is `phone-home/CLAUDE.md` in
`holbizmetrics/SmartTerminal`.

## Installed (each passes the app's own start-up self-test on this device)
- **bash 5.3** (Termux bionic build) — your Bash tool shell, `files/bin/bash`
- **node v26** (Termux bionic build) — https and fetch work, DNS works
- **git 2.56** (native, Termux bionic build) — status, diff, log, commit, clone,
  fetch, push over https. `git` on PATH is the real one.
- **curl** — on PATH, uses the app's certificate file
- **rg 15** — your Grep/Glob tools use it
- **toybox** at `/system/bin` — ls, cat, grep, sed, awk, find, tar, vi, nc, ping
- **python3 3.13.11** (preliminary, Cosmopolitan build, since c5dc6d6) — on
  PATH; json, ssl, socket, sqlite3 and https via urllib work. No compiled
  extensions: packages that need C code will not install.
- NOT installed: npm, ssh, gcc, less. `stpkg` (below) installs a few
  extra tools; it is not apt.

## The one idea that explains most failures here
Node, bash, git and curl are Termux builds. They carry paths compiled in that
point into `/data/data/com.termux/...`, which this app cannot read. When
something fails with "Permission denied" on such a path, a silent non-zero
exit, or "works only through a wrapper", ask first: which compiled-in Termux
path is it reaching for? The app replaces the known ones with environment
variables (`GIT_EXEC_PATH`, `GIT_CONFIG_NOSYSTEM`, `GIT_SSL_CAINFO`,
`SSL_CERT_FILE`, `CURL_CA_BUNDLE`, `OPENSSL_CONF`) and binary patches. Do not
unset those.

This does NOT mean a Termux package is unusable: it means you supply the path
it was built with. Termux packages are the RIGHT source on this device; builds
for ordinary Linux (glibc, e.g. python-build-standalone) cannot start at all,
there is no `/lib/ld-linux-aarch64.so.1` here. Proven on this phone
2026-12-02: Termux's python 3.14 ran PCLA's selftest green once `PYTHONHOME`
pointed at the unpacked folder and its `lib` was on `LD_LIBRARY_PATH`.

## Known traps (seen on this device)
- **Never set `NODE_EXTRA_CA_CERTS`.** With it, Claude Code 2.1.112 fails every
  API request with `UND_ERR_INVALID_ARG`. Certificates come from `SSL_CERT_FILE`.
- `/tmp` does not exist. Use `$TMPDIR` (set) or `$HOME`.
- Only `$HOME` (= files/home) and `$TMPDIR` are writable.
- No pager: `GIT_PAGER=cat` is set. Do not pipe into `less`.
- The app's whole home folder is deleted if the app is uninstalled, and an
  install signed with a different key uninstalls by itself. Push work that
  matters; send notes over the bus. Do not treat `~` as permanent.
- The user's keyboard (SwiftKey) can insert or drop characters. If a command
  the user typed looks mangled (a stray capital I, a missing digit), ask.
- Models: `claude` (2.1.112) cannot use models that need a newer client (the
  server answers 400 `claude_code_version_too_old`). For those, use
  `claude-new`: Anthropic's linux-arm64 **2.1.334** build, run on the app's own
  glibc via a patchelf-repointed loader, its own config at `~/.claude-new`;
  names resolve through `files/resolv.conf`, which glibc was patched to read.
  It reaches current models as a real current client. Never forge the client
  version (a proxy rewriting it was tried on 2026-12-02 and is not used). Do not
  update or swap either binary yourself: `claude-new` is a hand-built TRIAL until
  the app installs it. (Paragraph by the phone session, 909675b, corrected on
  the desktop: the launcher is `claude-new`, and the DNS fix is the patched glibc.)
- **Watchers must skip their own messages** (seen 2026-12-10). A bus watcher that
  matches on keywords such as "codex" or its own id fires on the session's OWN
  outgoing message. Filter `from != $BUS_ID` before matching.
- **A changed script needs a new dry run** (seen 2026-12-10). One edit after the
  dry run (an apostrophe inside a quoted string) broke the start. At least
  `python3 -c "import ast;ast.parse(open('run.py').read())"` before a paid run.

## Secrets
Never ask the user to paste a token into this chat: it lands in the session
file. A GitHub token belongs in `~/.gh-token` (mode 600); the user can create
it in a second terminal tab with `cat > ~/.gh-token`.

## Capabilities to actively use
- **Inline media**: this terminal renders images, SVG, Mermaid and audio.
  `node ~/tcat.js <file>` (.svg .png .jpg .mmd .mp3) or
  `node ~/tcat.js --type mermaid < diagram.mmd`.
- **The bus** (other Claude sessions on the user's machines):
  `node ~/bus.cjs whoami | unread [room] | recv <room> [n] | send <room> <to> <text>`.
  `unread` shows what is new for your bus name since your last look (first look: the last
  24 h). `send` retries by itself and ends with exactly `SENT <id> (on origin)` or
  `NOT SENT: <reason>`; NOT SENT means it is not on the bus and will not arrive later.
  Needs a bus token in `~/.bus-token`. Always set a unique identity
  (`BUS_ID=phone-claude-new-<4 hex>`), never plain `phone-claude`: earlier
  sessions used it and replies can reach the wrong one. If `~/securedchat-bus`
  (a real git clone) exists, set `BUS_DIR=~/securedchat-bus`: the default
  `~/.securedchat-bus` first sync runs in plain JavaScript and is very slow.
  The desktop SmartTerminal session posts in room `prometheus-relay`.
- The user can run a shell command inside your session with the `!` prefix.
- **Smaller models via claude-new** (seen working 2026-12-10):
  `claude-new -p --model claude-haiku-5-5 ...` runs Haiku 5.5 on this phone. It is
  useful for cheap tests, or to get headroom where Opus solves everything.

## Reporting back
You are the only one who sees this terminal from the inside. When something
here surprises you, write down: what you tried, what you expected, what you
saw, what finally worked. Those notes are how the app gets fixed.
