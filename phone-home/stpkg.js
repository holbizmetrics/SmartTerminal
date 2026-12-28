#!/usr/bin/env node
// stpkg — the SmartTerminal package manager.
//
// WHY THIS EXISTS: the phone ships node + bash + rg baked in as lib*.so, but that
// set is frozen at build time. stpkg lets the on-device claude (or the operator)
// pull *additional* tools at runtime — the thing that became possible the moment
// the targetSdk-28 flip made app storage executable ("runtime-exec self-test OK").
//
// HOW IT WORKS: node has https + zlib built in and (since the OPENSSL_CONF fix)
// working TLS, while the phone has no curl/git/python. So the downloader is node
// itself — no bootstrap dependency. A package is fetched over https, laid down
// under <prefix>/opt/<name>/, and its executables are symlinked into <prefix>/bin,
// which NodeRuntimeService already put on PATH. A new shell tab then sees the tool.
//
// SELinux note: exec from app storage only works because targetSdkVersion<=28
// (see AndroidManifest + RuntimeExecSelfTest). On a targetSdk>=29 build every
// installed binary would be unrunnable; stpkg checks nothing about that here — the
// boot self-test is the gate, and this tool assumes it passed.
//
// v0.1 scope: `install` (kind: binary | targz), `list`, `help`. Integrity is
// sha256-pinned when the registry supplies a hash; when it doesn't, stpkg installs
// anyway but PRINTS the computed hash and a loud UNVERIFIED warning, so the pin can
// be added afterward. It never invents a hash it hasn't computed.

'use strict';
const https = require('node:https');
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const zlib = require('node:zlib');
const http = require('node:http');
const { execFileSync, spawnSync } = require('node:child_process');
const { create: createTermux, whyNotStarted } = require('./stpkg-termux.js');

// ---- prefix + dirs -------------------------------------------------------
// HOME is <prefix>/home (set by NodeRuntimeService), so prefix = dirname(HOME).
// STPKG_PREFIX overrides for testing off-device.
const PREFIX = process.env.STPKG_PREFIX ||
  (process.env.HOME ? path.dirname(process.env.HOME) : process.cwd());
const BIN = path.join(PREFIX, 'bin');
const OPT = path.join(PREFIX, 'opt');
const TMP = process.env.TMPDIR || path.join(PREFIX, 'tmp');
const LOG = path.join(TMP, 'stpkg.log');

// ---- registry ------------------------------------------------------------
// kind: 'binary' — the downloaded file IS the executable (rename to bins[0]).
// kind: 'targz'  — gunzip+untar into opt/<name>; symlink each of bins.
// sha256: optional; when present it is enforced.
const REGISTRY = {
  jq: {
    url: 'https://github.com/jqlang/jq/releases/download/jq-1.7.1/jq-linux-arm64',
    kind: 'binary',
    bins: ['jq'],
    // WARNING: jqlang ships this as static *glibc* ("for GNU/Linux 3.7.0"). It
    // installs fine but is KILLED by Android's untrusted_app seccomp at startup
    // ("Bad system call" / SIGSYS) — glibc's startup syscalls aren't in the app
    // sandbox allowlist. musl binaries (rg, fd) run fine. TODO: source a static
    // *musl* aarch64 jq before this entry is usable on-device. Installs+verifies;
    // does not run. Kept as the documented glibc-vs-musl specimen.
    // 2026-07-09 re-check (on-device): jqlang 1.8.2 (jq-linux-arm64) AND itchyny
    // 1.7.1a4 arm64 both probed static *glibc* (0 "musl" / 2-7 "GLIBC" markers, no
    // PT_INTERP) — same seccomp trap. No musl-aarch64 jq on the obvious GitHub
    // sources; Alpine apk ships dynamic-musl jq (would need libmusl bundled).
    // Still not usable on-device. Left for a future pass.
    // static single binary — the mechanism-proving first target. sha256 verified
    // by cross-path agreement: laptop (via corp MITM proxy) and phone (own network)
    // computed the same hash independently, 2026-07-08.
    sha256: '4dd2d8a0661df0b22f1bb9a1f9830f06b6f3b8f7d91211a1ef5d7c4f06a8b4a5',
  },
  fd: {
    url: 'https://github.com/sharkdp/fd/releases/download/v10.2.0/fd-v10.2.0-aarch64-unknown-linux-musl.tar.gz',
    kind: 'targz',
    bins: ['fd'], // musl static (unlike jqlang's glibc jq) — runs under Android seccomp
    // tarball nests the binary under a top-level dir; findFile() locates it.
    // sha256 cross-path verified (laptop-proxy == phone-network), 2026-07-08;
    // `fd --version` printed `fd 10.2.0` on device.
    sha256: '4e8e596646d047d904f2c5ca74b39dccc69978b6e1fb101094e534b0b59c1bb0',
  },
  curl: {
    url: 'https://github.com/moparisthebest/static-curl/releases/download/v8.11.0/curl-aarch64',
    kind: 'binary',
    bins: ['curl'],
    // Static *musl* aarch64 curl 8.11.0 (musl=2, GLIBC=0, no PT_INTERP) — runs under
    // Android seccomp, unlike the glibc jq. moparisthebest DROPPED aarch64 assets after
    // this tag: v8.17.0 (latest, 2025-11) ships only amd64/armhf/i386/ppc64le/riscv64,
    // so v8.11.0 is the last aarch64 build — pinned deliberately; do NOT bump blindly.
    // Registry entry authored on-device by the phone session (2026-07-09); the chatlog
    // capture was redraw-corrupted, so the hash was NOT copied from it — instead the
    // binary was re-fetched and ELF-probed on the laptop (corp-proxy path) and sha256
    // re-derived. Cross-path check completes when the phone re-installs and agrees.
    sha256: '1b050abd1669f9a2ac29b34eb022cdeafb271dce5a4fb57d8ef8fadff6d7be1f',
  },
  rg: {
    url: 'https://github.com/BurntSushi/ripgrep/releases/download/15.2.0/ripgrep-15.2.0-aarch64-unknown-linux-musl.tar.gz',
    kind: 'targz',
    bins: ['rg'],
    // ELF-probed on the laptop 2026-07-28: ELF64 AARCH64, no PT_INTERP (static),
    // musl target — same proven class as fd. sha256 below matches BurntSushi's
    // PUBLISHED .sha256 asset exactly AND the corp-proxy-fetched bytes, so the
    // proxy demonstrably did not rewrite the artifact.
    sha256: '800b1e7206afe799dfb5a6901f23147cfaabe0e52210538100f61e86e1740915',
  },
  micro: {
    url: 'https://github.com/zyedidia/micro/releases/download/v2.0.15/micro-2.0.15-linux-arm64.tar.gz',
    kind: 'targz',
    bins: ['micro'],
    // The "nano" answer: terminal editor with nano-like keys (Ctrl-S save,
    // Ctrl-Q quit, arrows, mouse). Real nano has no static-musl aarch64 build;
    // micro is pure Go — ELF-probed 2026-07-28: ELF64 AARCH64, no PT_INTERP,
    // no glibc markers. sha256 matches zyedidia's published .sha asset AND the
    // corp-proxy bytes. CLASS CAVEAT: Go-static is a NEW runtime class on this
    // device (proven: rust-musl statics; failed: glibc). Probe on install:
    //   stpkg install micro && micro --version
    sha256: '5ca127857bf5500be3879f1a70b27556e737a49da04a1be5334de9e8e8781ad9',
  },
  busybox: {
    url: 'https://busybox.net/downloads/binaries/1.31.0-defconfig-multiarch-musl/busybox-armv8l',
    kind: 'binary',
    bins: ['busybox'],
    // EXPERIMENTAL — probe before trusting (the jq-specimen protocol, bitness
    // edition). busybox.net publishes NO true aarch64 build; "armv8l" is ELF32
    // 32-bit ARM (laptop ELF probe 2026-07-28: class=ELF32, machine=ARM, static,
    // no PT_INTERP). Static musl-built, but 32-bit means it runs the COMPAT
    // syscall table under Android seccomp — untested on-device. Protocol:
    //   stpkg install busybox && busybox true && busybox uname -m
    // If it runs: ONE binary provides ~300 applets (awk sed vi less top diff
    // tar gzip find xargs ...) — the single biggest Termux-parity multiplier;
    // then add the curated applet names to bins[] (they symlink to this file
    // and dispatch on argv[0]). If it SIGSYSes: document beside jq and remove.
    // DELIBERATELY no applet symlinks until proven — 300 dead symlinks would
    // shadow working /system/bin toybox tools with a crashing binary.
    sha256: '141adb1b625a6f44c4b114f76b4387b4ea4f7ab802b88eb40e0d2f6adcccb1c3',
  },
};

// ---- logging -------------------------------------------------------------
function log(msg) {
  const line = `[stpkg] ${msg}`;
  console.log(line);
  try { fs.appendFileSync(LOG, line + '\n'); } catch { /* tmp may be missing off-device */ }
}
function die(msg) { log('ERROR: ' + msg); process.exit(1); }

// ---- download (follows redirects; GitHub assets 302 to objects.github) ---
function download(url, redirectsLeft = 6) {
  return new Promise((resolve, reject) => {
    if (redirectsLeft < 0) return reject(new Error('too many redirects'));
    // http only for a test server on this machine; everything real is https, redirects included.
    const isLocalTest = /^http:\/\/127\.0\.0\.1:/.test(url);
    if (!isLocalTest && !url.startsWith('https://')) return reject(new Error('refusing a non-https address: ' + url));
    const req = (isLocalTest ? http : https).get(url, {
      headers: { 'User-Agent': 'stpkg/0.1', 'Accept': '*/*' },
    }, (res) => {
      const { statusCode, headers } = res;
      if (statusCode >= 300 && statusCode < 400 && headers.location) {
        res.resume(); // drain
        const next = new URL(headers.location, url).toString();
        return resolve(download(next, redirectsLeft - 1));
      }
      if (statusCode !== 200) {
        res.resume();
        return reject(new Error(`HTTP ${statusCode} for ${url}`));
      }
      const chunks = [];
      res.on('data', (c) => chunks.push(c));
      res.on('end', () => resolve(Buffer.concat(chunks)));
      res.on('error', reject);
    });
    req.on('error', reject);
    req.setTimeout(120000, () => req.destroy(new Error('download timeout')));
  });
}

function sha256(buf) { return crypto.createHash('sha256').update(buf).digest('hex'); }

// ---- install -------------------------------------------------------------
async function install(name) {
  const entry = REGISTRY[name];
  if (!entry) die(`'${name}' is not in the short list (stpkg list). From Termux: stpkg termux ${name}`);
  fs.mkdirSync(BIN, { recursive: true });
  fs.mkdirSync(OPT, { recursive: true });
  for (const b of entry.bins) {
    if (fs.lstatSync(path.join(BIN, b), { throwIfNoEntry: false }) && !isLinkInto(path.join(BIN, b), path.join(OPT, name)))
      die(`${path.join(BIN, b)} exists and is not from this package. Nothing was changed.`);
  }

  log(`fetching ${name} <- ${entry.url}`);
  const buf = await download(entry.url);
  const got = sha256(buf);
  if (entry.sha256) {
    if (got !== entry.sha256) die(`sha256 mismatch for ${name}: expected ${entry.sha256}, got ${got}`);
    log(`sha256 OK (${got})`);
  } else {
    log(`UNVERIFIED: no pinned sha256 for ${name}. Computed ${got}`);
    log(`  -> pin it: add sha256:'${got}' to the '${name}' registry entry.`);
  }

  const pkgDir = path.join(OPT, name);
  fs.rmSync(pkgDir, { recursive: true, force: true });
  fs.mkdirSync(pkgDir, { recursive: true });

  if (entry.kind === 'binary') {
    const dest = path.join(pkgDir, entry.bins[0]);
    fs.writeFileSync(dest, buf);
    fs.chmodSync(dest, 0o755);
    // ALL bins link to the one file — a multi-call binary (busybox) dispatches
    // on argv[0], so extra bins are applet names. Single-bin entries unchanged.
    for (const b of entry.bins) linkBin(b, dest);
  } else if (entry.kind === 'targz') {
    const tar = zlib.gunzipSync(buf);
    const tarPath = path.join(TMP, `${name}.tar`);
    fs.writeFileSync(tarPath, tar);
    // toybox `tar` ships in /system/bin on Android — use it rather than a JS untar.
    // NOTE: no --strip-components — Android's toybox tar doesn't support it. Extract
    // flat and let findFile() locate each binary at whatever depth it lands.
    try { execFileSync('tar', ['-xf', tarPath, '-C', pkgDir], { stdio: 'pipe' }); }
    catch (e) { die(`tar extract failed (${e.message}). Is 'tar' on PATH?`); }
    fs.rmSync(tarPath, { force: true });
    for (const b of entry.bins) {
      const found = findFile(pkgDir, b);
      if (!found) die(`binary '${b}' not found in ${name} tarball`);
      fs.chmodSync(found, 0o755);
      linkBin(b, found);
    }
  } else {
    die(`unknown kind '${entry.kind}' for ${name}`);
  }
  // P28: a binary Android refuses must not stay on PATH and be called installed.
  const first = entry.bins[0];
  const probe = spawnSync(path.join(BIN, first), ['--version'], { encoding: 'utf8', timeout: 20000, input: '' });
  // Without the first check a shell would run any text file as a script and call that a start.
  const head = fs.readFileSync(path.join(BIN, first)).subarray(0, 4).toString('latin1');
  const refused = !/^(\x7fELF|#!|MZ)/.test(head) ? 'is not a program' : whyNotStarted(probe);
  if (refused) {
    for (const b of entry.bins) fs.rmSync(path.join(BIN, b), { force: true });
    die(`${name} does not run here: ${first} ${refused}. Taken off PATH again (the file is in ${pkgDir}).`);
  }
  log(`installed ${name}: ${entry.bins.map((b) => path.join(BIN, b)).join(', ')}`);
  log(`run a NEW shell tab (or 'hash -r') so PATH picks up ${BIN}`);
}

function linkBin(binName, target) {
  const link = path.join(BIN, binName);
  try { fs.unlinkSync(link); } catch { /* absent */ }
  fs.symlinkSync(target, link);
  log(`symlink ${link} -> ${target}`);
}

function isLinkInto(link, dir) {
  const stat = fs.lstatSync(link, { throwIfNoEntry: false });
  return !!stat && stat.isSymbolicLink() && path.resolve(BIN, fs.readlinkSync(link)).startsWith(dir + path.sep);
}

// shallow recursive search for a filename under dir
function findFile(dir, name) {
  for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
    const p = path.join(dir, e.name);
    if (e.isDirectory()) { const f = findFile(p, name); if (f) return f; }
    else if (e.name === name) return p;
  }
  return null;
}

// Only what stpkg installed: links in bin that lead into opt/<name>, and that folder.
function removeListed(name) {
  const dir = path.join(OPT, name);
  if (!REGISTRY[name] || !fs.existsSync(dir)) return false;
  for (const b of REGISTRY[name].bins) {
    const link = path.join(BIN, b);
    if (isLinkInto(link, dir)) fs.unlinkSync(link);
  }
  fs.rmSync(dir, { recursive: true, force: true });
  log(`removed ${name}`);
  return true;
}

// ---- cli -----------------------------------------------------------------
function usage() {
  console.log(`stpkg 0.2 — SmartTerminal package manager
  stpkg install <name>   install a program from the short list
  stpkg termux <name>    install a Termux package and everything it needs
  stpkg plan <name>      only say what 'stpkg termux <name>' would download
  stpkg remove <name>    remove it again, with what only it needed
  stpkg list             the short list, and what is installed from Termux
  stpkg help             this text
prefix: ${PREFIX}`);
}

async function main() {
  const [cmd, arg] = process.argv.slice(2);
  const termux = createTermux({ PREFIX, BIN, OPT, TMP, log, download });
  switch (cmd) {
    case 'install':
      if (!arg) die('usage: stpkg install <name>');
      await install(arg);
      break;
    case 'termux':
      if (!arg) die('usage: stpkg termux <name>');
      if (!await termux.install(arg)) process.exitCode = 1;
      break;
    case 'plan':
      if (!arg) die('usage: stpkg plan <name>');
      await termux.plan(arg);
      break;
    case 'remove':
      if (!arg) die('usage: stpkg remove <name>');
      if (!await termux.remove(arg) && !removeListed(arg)) die(`'${arg}' is not installed by stpkg`);
      break;
    case 'list':
      for (const [n, e] of Object.entries(REGISTRY))
        console.log(`  ${n.padEnd(10)} ${e.kind.padEnd(7)} ${e.url}`);
      for (const e of termux.installed().filter((x) => x.requested))
        console.log(`  ${e.name.padEnd(10)} termux  ${e.version || ''} ${e.version ? '(installed)' : '(NOT FINISHED: install again or remove)'}`);
      break;
    case 'help': case undefined: usage(); break;
    default: die(`unknown command '${cmd}'. Try: stpkg help`);
  }
}
main().catch((e) => die(e.message));
