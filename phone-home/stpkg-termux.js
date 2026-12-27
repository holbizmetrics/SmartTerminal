// stpkg-termux — install Termux packages (.deb), with their dependencies, into SmartTerminal.
//
// It owns <prefix>/opt/termux and keeps three rules:
//   1. A package is unpacked only if its sha256 equals the one in Termux's index.
//   2. A program in <prefix>/bin that this module did not put there is never replaced.
//   3. "Installed" is said only after the program really started once (phone wish P28).
//
// Layout:  opt/termux/usr/{bin,lib,share,...}   what Termux keeps in /data/data/com.termux/files/usr
//          opt/termux/db/<package>.json         version, dependencies, files, launchers
//          bin/<program>                        a two-line launcher that sets LD_LIBRARY_PATH
//
// Known limits, on purpose:
//   - Termux programs have /data/data/com.termux/... compiled in. Libraries are found anyway
//     (LD_LIBRARY_PATH wins over the RUNPATH); built-in config or data paths are NOT redirected.
//   - Install scripts inside the packages (postinst) are not run; they are named in the output.
//   - The index is trusted because it comes over https from packages.termux.dev. Its GPG
//     signature is not checked (there is no gpg here), so the sha256 proves "this is what the
//     server lists", not more.
//   - Version conditions in dependencies are ignored: the index holds one version of each package.
'use strict';
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const { spawnSync } = require('node:child_process');

const TERMUX_USR = 'data/data/com.termux/files/usr/';
const LAUNCHER_MARK = '# stpkg-termux launcher for ';
const SKIPPED_DIRS = ['share/man/', 'share/doc/', 'share/info/', 'include/', 'lib/pkgconfig/', 'lib/cmake/'];

// Node cannot unpack xz, the bundled Python can. It unpacks one .deb into a folder and reports what
// it did as JSON. The JSON is the proof of success: this Python's exit code is 0 even on an error.
const UNPACK_PY = String.raw`
import io, json, os, sys, tarfile
deb, out, prefix = sys.argv[1:4]
skipped_dirs = tuple(json.loads(sys.argv[4]))
result = {"files": [], "links": [], "scripts": [], "error": None}
def inside(rel):
    parts = rel.split("/")
    return bool(rel) and not rel.startswith("/") and ".." not in parts and "\\" not in rel
try:
    blob = open(deb, "rb").read()
    if blob[:8] != b"!<arch>\n": raise ValueError("not a .deb file")
    off, saw_data = 8, False
    while off + 60 <= len(blob):
        name = blob[off:off+16].decode().strip().rstrip("/")
        size = int(blob[off+48:off+58].decode().strip())
        body = blob[off+60:off+60+size]
        off += 60 + size + (size % 2)
        if name.startswith("control.tar"):
            with tarfile.open(fileobj=io.BytesIO(body), mode="r:*") as tf:
                result["scripts"] = [os.path.basename(m.name) for m in tf if os.path.basename(m.name) in ("preinst", "postinst")]
        if not name.startswith("data.tar"): continue
        saw_data = True
        with tarfile.open(fileobj=io.BytesIO(body), mode="r:*") as tf:
            for m in tf:
                full = m.name[2:] if m.name.startswith("./") else m.name
                if m.isdir(): continue
                if not full.startswith(prefix): raise ValueError("file outside the Termux folder: " + m.name)
                rel = full[len(prefix):]
                if not inside(rel): raise ValueError("unsafe path: " + m.name)
                if rel.startswith(skipped_dirs) or rel.endswith(".a"): continue
                if m.issym():
                    result["links"].append([rel, m.linkname]); continue
                # Android forbids hard links in app storage, so a hard link becomes a copy.
                if not (m.isreg() or m.islnk()): raise ValueError("unexpected entry type: " + m.name)
                dest = os.path.join(out, *rel.split("/"))
                os.makedirs(os.path.dirname(dest), exist_ok=True)
                with tf.extractfile(m) as src, open(dest, "wb") as dst: dst.write(src.read())
                result["files"].append([rel, 0o755 if m.mode & 0o111 else 0o644])
    if not saw_data: raise ValueError("no data.tar in the .deb")
except Exception as e:
    result["error"] = type(e).__name__ + ": " + str(e)
sys.stdout.buffer.write(("STPKG-JSON " + json.dumps(result) + "\n").encode())
`;

const mb = (bytes) => (bytes / 1e6).toFixed(1) + ' MB';

// ---- the index ------------------------------------------------------------
function parseIndex(text) {
  const byName = new Map(), providers = new Map();
  for (const block of text.split(/\n\n+/)) {
    const fields = {};
    for (const line of block.split('\n')) {
      const m = /^([A-Za-z0-9-]+): (.*)$/.exec(line);
      if (m) fields[m[1]] = m[2].trim();
    }
    if (!fields.Package || !fields.Filename || !fields.SHA256) continue;
    byName.set(fields.Package, fields);
    for (const p of dependencyGroups(fields.Provides)) providers.set(p[0], fields.Package);
  }
  return { byName, providers };
}
// "a (>= 1), b | c" -> [['a'], ['b', 'c']]
function dependencyGroups(value) {
  return (value || '').split(',').map((g) => g.split('|').map((n) => n.trim().split(/[\s(:]/)[0]).filter(Boolean)).filter((g) => g.length);
}
function resolveName(index, name) {
  return index.byName.has(name) ? name : index.providers.get(name) || null;
}
// Every package needed for `name`, itself included. Throws if one is not in the index.
function closure(index, name) {
  const wanted = resolveName(index, name);
  if (!wanted) throw new Error(`Termux has no package '${name}'`);
  const found = new Map(), queue = [wanted];
  while (queue.length) {
    const current = queue.pop();
    if (found.has(current)) continue;
    const pkg = index.byName.get(current), needs = [];
    for (const group of [...dependencyGroups(pkg['Pre-Depends']), ...dependencyGroups(pkg.Depends)]) {
      const pick = group.map((n) => resolveName(index, n)).find(Boolean);
      if (!pick) throw new Error(`'${current}' needs '${group.join(' | ')}', which is not in Termux's index`);
      needs.push(pick);
    }
    found.set(current, needs);
    queue.push(...needs);
  }
  return { wanted, needs: found };
}

// ---- the installer --------------------------------------------------------
function create({ PREFIX, BIN, OPT, TMP, log, download }) {
  const ROOT = path.join(OPT, 'termux'), USR = path.join(ROOT, 'usr'), DB = path.join(ROOT, 'db');
  const REPO = process.env.STPKG_TERMUX_REPO || 'https://packages.termux.dev/apt/termux-main';
  const PYTHON = process.env.STPKG_PYTHON || path.join(BIN, 'python3');
  const SHELL = process.env.STPKG_SH || '/system/bin/sh';
  const dbFile = (name) => path.join(DB, name + '.json');
  const readDb = (name) => { try { return JSON.parse(fs.readFileSync(dbFile(name), 'utf8')); } catch (e) { if (e.code === 'ENOENT') return null; throw e; } };
  const installed = () => (fs.existsSync(DB) ? fs.readdirSync(DB) : []).filter((f) => f.endsWith('.json')).map((f) => readDb(f.slice(0, -5)));

  async function loadIndex() {
    return parseIndex((await download(`${REPO}/dists/stable/main/binary-aarch64/Packages`)).toString('utf8'));
  }

  async function makePlan(name) {
    const index = await loadIndex();
    const { wanted, needs } = closure(index, name);
    const todo = [...needs.keys()].filter((n) => (readDb(n) || {}).version !== index.byName.get(n).Version);
    const sum = (field) => todo.reduce((s, n) => s + Number(index.byName.get(n)[field] || 0), 0);
    return { index, wanted, needs, todo, downloadBytes: sum('Size'), installedBytes: sum('Installed-Size') * 1024 };
  }
  function describe(plan) {
    log(`${plan.wanted} ${plan.index.byName.get(plan.wanted).Version}: ${plan.needs.size} packages in all, ${plan.todo.length} to fetch, ${mb(plan.downloadBytes)} to download, up to ${mb(plan.installedBytes)} on disk`);
  }

  // A download that was already checked is kept until the install is through, so a retry resumes.
  async function fetchChecked(pkg, cacheDir) {
    const file = path.join(cacheDir, pkg.SHA256 + '.deb');
    const hash = (buf) => crypto.createHash('sha256').update(buf).digest('hex');
    if (fs.existsSync(file) && hash(fs.readFileSync(file)) === pkg.SHA256) return file;
    const url = `${REPO}/${pkg.Filename.split('/').map(encodeURIComponent).join('/')}`;
    let failure;
    for (let attempt = 1; attempt <= 3; attempt++) {
      try {
        const buf = await download(url);
        const got = hash(buf);
        if (got !== pkg.SHA256) throw new Error(`sha256 mismatch for ${pkg.Package}: index says ${pkg.SHA256}, got ${got}`);
        fs.writeFileSync(file + '.part', buf);
        fs.renameSync(file + '.part', file);
        return file;
      } catch (e) { failure = e; }
    }
    throw failure;
  }

  function unpack(deb, outDir) {
    const slashed = (p) => p.split(path.sep).join('/');   // this Python knows only '/', also on Windows (tests)
    const run = spawnSync(PYTHON, ['-I', '-c', UNPACK_PY, slashed(deb), slashed(outDir), TERMUX_USR, JSON.stringify(SKIPPED_DIRS)], { encoding: 'utf8', maxBuffer: 1 << 28 });
    const line = (run.stdout || '').split('\n').find((l) => l.startsWith('STPKG-JSON '));
    if (!line) throw new Error(`unpacking failed: ${run.error ? run.error.message : (run.stderr || 'no output from ' + PYTHON).trim().slice(-300)}`);
    const result = JSON.parse(line.slice(11));
    if (result.error) throw new Error(`unpacking failed: ${result.error}`);
    return result;
  }

  // Where a package's symlink must point here, or null if it leads out of the package tree.
  function linkTarget(rel, target) {
    const abs = target.startsWith('/' + TERMUX_USR) ? target.slice(TERMUX_USR.length + 1) : target.startsWith('/') ? null : path.posix.join(path.posix.dirname(rel), target);
    if (abs === null || path.posix.normalize(abs).startsWith('..')) return null;
    return path.posix.relative(path.posix.dirname(rel), path.posix.normalize(abs)) || '.';
  }

  function place(source, rel, mode) {
    const dest = path.join(USR, rel);
    fs.mkdirSync(path.dirname(dest), { recursive: true });
    fs.rmSync(dest, { force: true });     // a running program keeps its old file
    fs.renameSync(source, dest);
    fs.chmodSync(dest, mode);
  }

  const isOurs = (launcher) => { try { return fs.readFileSync(launcher, 'latin1').includes(LAUNCHER_MARK); } catch (e) { if (e.code === 'ENOENT') return true; throw e; } };

  function writeLauncher(program, pkgName) {
    const launcher = path.join(BIN, program);
    // lstat too: a dangling symlink (the app's own links) is "not there" for readFile
    const present = fs.lstatSync(launcher, { throwIfNoEntry: false });
    if (present && (present.isSymbolicLink() || !isOurs(launcher))) return false;
    const target = path.join(USR, 'bin', program);
    const head = fs.readFileSync(target).subarray(0, 200).toString('latin1');
    // A script's "#!/data/data/com.termux/.../python" cannot be reached here: name its interpreter instead.
    const shebang = /^#!\s*(\S+)(?:[ \t]+(\S+))?/.exec(head);
    const interpreter = shebang ? path.posix.basename(/\/env$/.test(shebang[1]) ? shebang[2] || 'sh' : shebang[1]) + ' ' : '';
    fs.writeFileSync(launcher, `#!${SHELL}\n${LAUNCHER_MARK}${pkgName}\nexport LD_LIBRARY_PATH="${path.join(USR, 'lib')}\${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"\nexec ${interpreter}"${target}" "$@"\n`);
    fs.chmodSync(launcher, 0o755);
    return true;
  }

  async function install(name) {
    const plan = await makePlan(name);
    describe(plan);
    const { index, wanted, needs, todo } = plan;
    fs.mkdirSync(DB, { recursive: true }); fs.mkdirSync(BIN, { recursive: true }); fs.mkdirSync(TMP, { recursive: true });
    const disk = fs.statfsSync(ROOT), free = disk.bavail * disk.bsize;
    const need = plan.downloadBytes + 2 * plan.installedBytes;
    if (todo.length && free < need) throw new Error(`not enough space: ${mb(need)} needed while installing, ${mb(free)} free. Nothing was changed.`);

    const cache = path.join(TMP, 'stpkg-termux-cache'), stage = path.join(ROOT, 'stage-' + process.pid);
    fs.mkdirSync(cache, { recursive: true });
    const debs = new Map(), waiting = [...todo];
    let done = 0;
    const worker = async () => {
      for (let n; (n = waiting.shift());) {
        debs.set(n, await fetchChecked(index.byName.get(n), cache));
        if (++done % 20 === 0 || done === todo.length) log(`downloaded and checked ${done} of ${todo.length}`);
      }
    };
    await Promise.all([worker(), worker(), worker(), worker()]);

    // Everything is unpacked aside first; only when all of it worked are files moved into place.
    const scripts = [], outside = [];
    try {
      const unpacked = new Map();
      for (const n of todo) {
        try { unpacked.set(n, unpack(debs.get(n), path.join(stage, n))); }
        catch (e) { throw new Error(`${n}: ${e.message}. Nothing was changed.`); }
      }
      for (const [n, u] of unpacked) {
        const before = readDb(n);
        for (const [rel, mode] of u.files) place(path.join(stage, n, rel), rel, mode);
        for (const [rel, target] of u.links) {
          const here = linkTarget(rel, target), dest = path.join(USR, rel);
          if (here === null) { outside.push(`${rel} -> ${target}`); continue; }
          fs.mkdirSync(path.dirname(dest), { recursive: true });
          fs.rmSync(dest, { force: true });
          fs.symlinkSync(here, dest);
        }
        const files = [...u.files, ...u.links].map((f) => f[0]);
        if (u.scripts.length) scripts.push(n);
        fs.writeFileSync(dbFile(n), JSON.stringify({ name: n, version: index.byName.get(n).Version, needs: needs.get(n), requested: !!(before && before.requested), launchers: (before && before.launchers) || [], files }));
        if (before) deleteFiles(before.files.filter((f) => !files.includes(f)));
      }
    } finally { fs.rmSync(stage, { recursive: true, force: true }); }
    fs.rmSync(cache, { recursive: true, force: true });
    if (scripts.length) log(`note: install scripts not run for: ${scripts.join(', ')}`);
    if (outside.length) log(`note: links leading out of the package folder were left out: ${outside.join(', ')}`);

    // Only the package that was asked for gets commands; its dependencies stay out of PATH.
    const entry = readDb(wanted);
    const programs = entry.files.filter((f) => /^bin\/[^/]+$/.test(f)).map((f) => f.slice(4)).filter((p) => fs.existsSync(path.join(USR, 'bin', p)));
    const refused = [];
    entry.requested = true;
    entry.launchers = programs.filter((p) => writeLauncher(p, wanted) || (refused.push(p), false));
    fs.writeFileSync(dbFile(wanted), JSON.stringify(entry));
    if (refused.length) log(`kept the existing: ${refused.join(', ')} (already in ${BIN}, not from Termux; the new one is under ${path.join(USR, 'bin')})`);
    if (!entry.launchers.length) { log(`${wanted} is unpacked; it brings no new command.`); return true; }
    if (startOnce(entry.launchers.includes(wanted) ? wanted : entry.launchers[0], entry.launchers)) return true;
    // P28: what does not run must not sit on PATH and look installed.
    for (const p of entry.launchers) fs.rmSync(path.join(BIN, p), { force: true });
    entry.launchers = [];
    fs.writeFileSync(dbFile(wanted), JSON.stringify(entry));
    log(`its commands were taken off PATH. The files are in ${USR}; 'stpkg remove ${wanted}' deletes them.`);
    return false;
  }

  // Did it start? A non-zero exit is fine (not every program knows --version). Killed by a signal,
  // or the linker or shell refusing it, is not.
  function startOnce(program, launchers) {
    const run = spawnSync(SHELL, [path.join(BIN, program), '--version'], { encoding: 'utf8', timeout: 20000, input: '' });
    const text = `${run.stdout || ''}${run.stderr || ''}`.trim();
    const why = run.error ? run.error.message : run.signal ? `killed by ${run.signal}`
      : run.status > 128 ? `ended with ${run.status} (killed by signal ${run.status - 128})`
      : run.status === 126 || run.status === 127 || /CANNOT LINK EXECUTABLE|cannot locate symbol/.test(text) ? 'could not be started' : null;
    if (why) { log(`UNPACKED, BUT ${program} DOES NOT RUN: ${why}. ${text.slice(0, 400)}`); return false; }
    log(`installed: ${launchers.join(', ')}. ${program} started: ${text.split('\n')[0].slice(0, 120) || '(no output)'}`);
    return true;
  }

  function deleteFiles(files) {
    const folders = new Set();
    for (const rel of files) {
      fs.rmSync(path.join(USR, rel), { force: true });
      for (let d = path.posix.dirname(rel); d !== '.'; d = path.posix.dirname(d)) folders.add(d);
    }
    for (const d of [...folders].sort((a, b) => b.length - a.length)) {
      try { fs.rmdirSync(path.join(USR, d)); } catch (e) { if (!['ENOTEMPTY', 'ENOENT', 'EEXIST'].includes(e.code)) throw e; }
    }
  }

  // Removes a requested package and every dependency no other requested package still needs.
  function remove(name) {
    const entry = readDb(name);
    if (!entry) return false;
    const all = new Map(installed().map((e) => [e.name, e]));
    const keep = new Set(), queue = [...all.values()].filter((e) => e.requested && e.name !== name).map((e) => e.name);
    while (queue.length) { const n = queue.pop(); if (!keep.has(n) && all.has(n)) { keep.add(n); queue.push(...all.get(n).needs); } }
    const going = [...all.values()].filter((e) => !keep.has(e.name));
    const keptFiles = new Set([...keep].flatMap((n) => all.get(n).files));
    for (const p of entry.launchers) if (isOurs(path.join(BIN, p))) fs.rmSync(path.join(BIN, p), { force: true });
    for (const e of going) { deleteFiles(e.files.filter((f) => !keptFiles.has(f))); fs.rmSync(dbFile(e.name)); }
    if (keep.has(name)) {
      entry.requested = false; entry.launchers = [];
      fs.writeFileSync(dbFile(name), JSON.stringify(entry));
      log(`${name}: commands removed; the package stays, another one needs it`);
    }
    log(`removed ${going.length} package(s)${going.length ? ': ' + going.map((e) => e.name).join(', ') : ''}`);
    return true;
  }

  return { install, remove, installed, plan: async (name) => describe(await makePlan(name)) };
}

module.exports = { create, parseIndex, closure, dependencyGroups };
