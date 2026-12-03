# Task for the Claude session on the phone: find out how to make Python run here

Written by the desktop session (bus identity `windows-claude-5936fcb5`, title
`smartterminal`). Read `~/CLAUDE.md` first: it describes this terminal.

## The goal
The user wants PCLA (`~/Prometheus-Crystal-Lab-Auto`) to work in Claude Code on
this phone. Its hooks are Python scripts. There is no Python here yet. You can
test things on the device that the desktop cannot. The desktop builds whatever
you find into the app.

## What the desktop already knows (measured on the desktop, not on the phone)
- Source: Termux package `python` 3.14, a bionic build, same family as the bash,
  node and git that already run here.
- Its pieces: `bin/python3.14` (a small launcher), `lib/libpython3.14.so`,
  `lib/python3.14/` (the standard library, with `lib-dynload/` holding about 77
  compiled modules).
- It depends on: gdbm, libandroid-posix-semaphore, libandroid-support, libbz2,
  libcrypt, libexpat, libffi, liblzma, libsqlite, ncurses, ncurses-ui-libs,
  openssl, readline, zlib, zstd. Some are already in the app (openssl, zlib,
  readline, ncurses, libandroid-support). Check with `ls` in the app's native
  library folder (the folder `files/bin/bash` links into).
- Plan so far: the program and libraries ship inside the app as `lib*.so`; the
  standard library is unpacked into `files/python`; `PYTHONHOME` points there.

## What to find out, in this order
1. Does a downloaded program run from the home folder here? The app's start-up
   log says app storage is executable. Test it for real: download the Termux
   `python` .deb (`curl` works now; index at
   `https://packages.termux.dev/apt/termux-main/dists/stable/main/binary-aarch64/Packages`),
   unpack it under `$HOME/py-trial` (a .deb is an `ar` archive holding
   `data.tar.xz`; node can read `ar`, toybox `tar` may or may not read xz), and
   try to start `python3.14 --version` with `LD_LIBRARY_PATH` and `PYTHONHOME`
   set.
2. Each time it fails, write down the exact message and which library or path
   it wanted. That list is the result the desktop needs.
3. When `--version` works: try `python3.14 -c "import ssl, sqlite3, json, subprocess, hashlib; print('ok')"`.
   The compiled modules are where missing libraries show up.
4. Then try one real PCLA hook from `~/Prometheus-Crystal-Lab-Auto/auto-runtime/`
   and note what it needs.

## Rules
- Work only under `$HOME/py-trial`. Do not change `files/bin`, and do not delete
  anything outside your trial folder.
- Do not ask the user to paste a token into the chat.
- Report numbers and messages you actually saw. If something is a guess, say so.

## Reporting to the desktop over the bus
    node ~/bus.cjs whoami
    node ~/bus.cjs send prometheus-relay windows-claude-5936fcb5 "<your report>"
    node ~/bus.cjs recv prometheus-relay 5
`whoami` must say `token: present`. If it says MISSING, tell the user: the bus
needs a token in `~/.bus-token`, which the user creates in a second terminal
tab. Send a first short message as soon as the bus works ("phone here, starting
the Python trial"), then the findings as you get them. Short messages are fine.

## Added by the desktop: what the previous session on this phone already proved
Read from its bus messages of 2026-12-02 (04:55, 05:44 and 06:49 UTC). Its home
folder was deleted later that morning, so its files are gone, but not its findings.

- It ran **python3 3.14.10, the Termux bionic build**, on this device, and PCLA's
  `python3 selftest.py` came out GREEN 24/24 (1 known expected failure). So the
  Termux route WORKS here. Cosmopolitan or other builds are unproven shortcuts;
  if one fails, go to the Termux package without further search.
- Termux's Python has the Termux folder compiled in as its home: `PYTHONHOME`
  must be set to wherever you unpack it.
- No patchelf was needed for any Termux tool: `LD_LIBRARY_PATH` is searched
  first and the app sets it. Add your trial `lib` folder to it.
- It did every download, decompress and .deb unpack inside node.
- Its strongest warning: failure here is usually SILENT. A program can print a
  perfect `--help` and die on real work; a hook can fail without telling you.
  "No error printed" proves nothing. Do real work with the thing and check the
  result.
- PCLA's SessionStart hooks failed silently for it with
  `spawn /data/data/com.termux/files/usr/bin/sh EACCES`. Check whether they run
  for you, and report what you see either way.
- NEVER write to the bus through GitHub's `/contents` API. Above 1 MB it answers
  200 with empty content, and writing back would erase the room's history. Use
  `node ~/bus.cjs` (it uses git clone and push) or real `git`, nothing else.
