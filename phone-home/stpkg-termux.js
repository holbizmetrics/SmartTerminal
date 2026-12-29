// stpkg-termux — install Termux packages (.deb), with their dependencies, into SmartTerminal.
//
// It owns <prefix>/opt/termux and keeps these rules:
//   1. A package is unpacked only if its sha256 equals the one in Termux's index.
//   2. A program in <prefix>/bin that this module did not put there is never replaced.
//   3. "Installed" is said only after the program really started once (phone wish P28).
//   4. Nothing is written or deleted through a link that leads out of opt/termux/usr, also not
//      through a link inside a link: every folder is resolved for real before it is used.
//   5. A package cannot take over another package's file, unless it declares that it replaces it.
//   6. What an interrupted install left behind is on record: installing again finishes it,
//      `stpkg remove` deletes it. Only one stpkg changes things at a time.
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

// Names that end up in a path or in a launcher script. Everything else in the index is ignored.
const PACKAGE_NAME = /^[a-z0-9][a-z0-9+.-]*$/;
const PROGRAM_NAME = /^[\w+@:,.~[\]-]+$/;

// Did a program start? A non-zero exit is fine (not every program knows --version), and so is one
// that is still running. Not fine: killed by a signal, or refused by the shell or the linker.
// Returns the reason it did not start, or null. `run` is what spawnSync returned.
function whyNotStarted(run) {
  if (run.error && run.error.code === 'ETIMEDOUT') return null;
  if (run.error) return run.error.message;
  if (run.signal) return `killed by ${run.signal}`;
  if (run.status > 128 && run.status <= 192) return `ended with ${run.status} (killed by signal ${run.status - 128})`;
  if (run.status === 126 || run.status === 127) return `could not be started (${run.status})`;
  return /CANNOT LINK EXECUTABLE|cannot locate symbol/.test(`${run.stdout || ''}${run.stderr || ''}`) ? 'could not be started (linker)' : null;
}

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
    if (!PACKAGE_NAME.test(fields.Package || '') || !/^[0-9a-f]{64}$/.test(fields.SHA256 || '') || !fields.Filename) continue;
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
  const LOCK = path.join(ROOT, 'lock');
  const dbFile = (name) => path.join(DB, name + '.json');
  const writeDb = (entry) => { const f = dbFile(entry.name); fs.writeFileSync(f + '.part', JSON.stringify(entry)); fs.renameSync(f + '.part', f); };
  const readDb = (name) => { try { return JSON.parse(fs.readFileSync(dbFile(name), 'utf8')); } catch (e) { if (e.code === 'ENOENT') return null; throw e; } };
  const installed = () => (fs.existsSync(DB) ? fs.readdirSync(DB) : []).filter((f) => f.endsWith('.json')).map((f) => readDb(f.slice(0, -5)));

  async function loadIndex() {
    return parseIndex((await download(`${REPO}/dists/stable/main/binary-aarch64/Packages`)).toString('utf8'));
  }

  async function makePlan(name) {
    const index = await loadIndex();
    const { wanted, needs } = closure(index, name);
    const todo = [...needs.keys()].filter((n) => (readDb(n) || {}).version !== index.byName.get(n).Version);
    const sum = (field) => todo.reduce((s, n) => s + (Number(index.byName.get(n)[field]) || 0), 0);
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

  // When a process started, so that a number given out again (after a restart) is not mistaken for
  // the old process. '?' where the system does not tell.
  function startOf(pid) {
    try { return fs.readFileSync(`/proc/${pid}/stat`, 'latin1').replace(/^.*\)/s, '').trim().split(' ')[19] || '?'; } catch { return '?'; }
  }
  // One stpkg at a time. The lock holds "<process> <start>\n"; it counts only while that process lives.
  async function lockIsHeld() {
    let text = '';
    for (let look = 1; look <= 3; look++) {              // without the line end it is just being written, or was cut off
      try { text = fs.readFileSync(LOCK, 'latin1'); } catch (e) { if (e.code === 'ENOENT') return null; throw e; }
      if (text.endsWith('\n')) break;
      await new Promise((r) => setTimeout(r, 100));
    }
    const m = /^(\d+) (\S+)\n$/.exec(text);
    if (!m) return null;
    try { process.kill(Number(m[1]), 0); } catch { return null; }   // gone, or (EPERM) another user's: not a stpkg of this app
    const start = startOf(m[1]);
    return start !== '?' && m[2] !== '?' && start !== m[2] ? null : m[1];
  }
  function locked(work) {
    return async (...args) => {
      fs.mkdirSync(ROOT, { recursive: true });
      for (let attempt = 1; ; attempt++) {
        try { fs.writeFileSync(LOCK, `${process.pid} ${startOf(process.pid)}\n`, { flag: 'wx' }); break; } catch (e) { if (e.code !== 'EEXIST') throw e; }
        const owner = await lockIsHeld();
        if (owner || attempt > 1) throw new Error(`another stpkg (process ${owner || 'unknown'}) is at work. If that is wrong, delete ${LOCK}`);
        fs.rmSync(LOCK, { force: true });
      }
      try { return await work(...args); } finally { fs.rmSync(LOCK, { force: true }); }
    };
  }

  // The real folder behind a package path, every link on the way resolved. Refuses to leave USR.
  // Returns null if it does not exist and `make` is not set.
  function realFolder(relFolder, make) {
    if (make) fs.mkdirSync(USR, { recursive: true });
    if (!fs.existsSync(USR)) return null;
    const root = fs.realpathSync(USR);
    let current = root;
    for (const part of relFolder.split('/').filter((p) => p && p !== '.')) {
      let next = path.join(current, part);
      const stat = fs.lstatSync(next, { throwIfNoEntry: false });
      if (!stat) { if (!make) return null; fs.mkdirSync(next); }
      else if (stat.isSymbolicLink()) {
        if (!fs.existsSync(next)) { if (!make) return null; throw new Error(`refused: ${relFolder} leads through a link to nothing`); }
        next = fs.realpathSync(next);
        if (next !== root && !next.startsWith(root + path.sep)) throw new Error(`refused: ${relFolder} leads out of ${USR}`);
      }
      if (stat && !fs.statSync(next).isDirectory()) { if (!make) return null; throw new Error(`refused: ${relFolder} is not a folder`); }
      current = next;
    }
    return current;
  }
  const realPlace = (rel, make) => { const folder = realFolder(path.posix.dirname(rel), make); return folder && path.join(folder, path.posix.basename(rel)); };

  // Follows `target` from `folder` (both package paths) the way the system will, through every link
  // that `linkAt` knows. Returns the real package path, or null if it leaves the package tree.
  function follow(folder, target, linkAt) {
    const termux = '/' + TERMUX_USR;
    if (target.startsWith('/') && !(target + '/').startsWith(termux)) return null;
    const here = target.startsWith('/') ? [] : folder.split('/').filter((p) => p && p !== '.');
    const parts = (target.startsWith('/') ? target.slice(termux.length) : target).split('/');
    for (let hops = 0; parts.length;) {
      const part = parts.shift();
      if (!part || part === '.') continue;
      if (part === '..') { if (!here.length) return null; here.pop(); continue; }
      const link = linkAt([...here, part].join('/'));
      if (link === undefined) { here.push(part); continue; }
      if (++hops > 40) throw new Error(`links in a circle at ${[...here, part].join('/')}`);
      if (link.startsWith('/')) { if (!(link + '/').startsWith(termux)) return null; here.length = 0; parts.unshift(...link.slice(termux.length).split('/')); }
      else parts.unshift(...link.split('/'));
    }
    return here.join('/');
  }

  // Gives every file and link of the unpacked packages its REAL place, so that two names for one
  // place are seen as one, and drops links that lead out. `gone` are places the update clears.
  function settle(unpacked, gone, outside) {
    const root = fs.existsSync(USR) ? fs.realpathSync(USR) : null;
    let links = new Map();
    const linkAt = (rel) => {
      if (links.has(rel)) return links.get(rel);
      if (!root || gone.has(rel)) return undefined;
      const stat = fs.lstatSync(path.join(root, rel), { throwIfNoEntry: false });
      return stat && stat.isSymbolicLink() ? fs.readlinkSync(path.join(root, rel)).replace(/\\/g, '/') : undefined;
    };
    const real = (rel) => { const folder = follow('', path.posix.dirname(rel), linkAt); if (folder === null) throw new Error(`${rel} leads out of the package folder. Nothing was changed.`); return path.posix.join(folder, path.posix.basename(rel)); };
    const all = [...unpacked.values()].flatMap((u) => u.links);
    // A link may sit in a folder that is itself a link: repeat until the places no longer change.
    for (let round = 1; ; round++) {
      const next = new Map();
      for (const [rel, target] of all) {
        const at = real(rel), folder = path.posix.dirname(at);
        // The link itself is not followed here, only the folders on the way to its target.
        if (follow(folder, path.posix.dirname(target), linkAt) !== null && follow(folder, target, (r) => (r === at ? undefined : linkAt(r))) !== null) next.set(at, target);
      }
      const same = next.size === links.size && [...next].every(([k, v]) => links.get(k) === v);
      links = next;
      if (same) break;
      if (round > 40) throw new Error('the links of these packages do not settle. Nothing was changed.');
    }
    for (const u of unpacked.values()) {
      u.files = u.files.map(([rel, mode]) => [real(rel), mode, rel]);
      u.links = u.links.map(([rel, target]) => [real(rel), target, rel]).filter(([at, target]) => links.get(at) === target || (outside.push(`${at} -> ${target}`), false));
    }
  }
  // What to write into the link: Termux's own absolute paths become relative ones.
  const linkText = (at, target) => (target.startsWith('/') ? path.posix.relative(path.posix.dirname(at), target.slice(TERMUX_USR.length + 1) || '.') || '.' : target);

  // Makes room for one file or link. An empty folder may go, a folder with something in it may not.
  function clear(dest) {
    const stat = fs.lstatSync(dest, { throwIfNoEntry: false });
    if (stat && stat.isDirectory()) fs.rmdirSync(dest); else fs.rmSync(dest, { force: true });
  }

  function place(source, rel, mode) {
    const dest = realPlace(rel, true);
    clear(dest);                          // a running program keeps its old file
    fs.renameSync(source, dest);
    fs.chmodSync(dest, mode);
  }

  // Only a launcher this module wrote for exactly this package may be replaced or deleted.
  function isOurs(launcher, pkgName) {
    const stat = fs.lstatSync(launcher, { throwIfNoEntry: false });
    return !!stat && stat.isFile() && fs.readFileSync(launcher, 'latin1').split('\n')[1] === LAUNCHER_MARK + pkgName;
  }
  function deleteLaunchers(programs, pkgName) {
    for (const p of programs) if (isOurs(path.join(BIN, p), pkgName)) fs.rmSync(path.join(BIN, p));
  }

  function writeLauncher(program, pkgName) {
    const launcher = path.join(BIN, program);
    // lstat: a dangling symlink (one of the app's own links) counts as present
    if (fs.lstatSync(launcher, { throwIfNoEntry: false }) && !isOurs(launcher, pkgName)) return false;
    const target = path.join(USR, 'bin', program);
    const head = fs.readFileSync(target).subarray(0, 200).toString('latin1');
    // A script's "#!/data/data/com.termux/.../python" cannot be reached here: name its interpreter instead.
    const shebang = /^#!\s*(\S+)(?:[ \t]+(\S+))?/.exec(head);
    const interpreter = shebang ? path.posix.basename(/\/env$/.test(shebang[1]) ? shebang[2] || 'sh' : shebang[1]) : '';
    if (!PROGRAM_NAME.test(program) || (interpreter && !PROGRAM_NAME.test(interpreter))) return false;
    const part = path.join(ROOT, 'launcher.part');   // written aside, so there is never half a launcher on PATH
    fs.writeFileSync(part, `#!${SHELL}\n${LAUNCHER_MARK}${pkgName}\nexport LD_LIBRARY_PATH="${path.join(USR, 'lib')}\${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"\nexec ${interpreter && interpreter + ' '}"${target}" "$@"\n`);
    fs.chmodSync(part, 0o755);
    fs.renameSync(part, launcher);
    return true;
  }

  // Half-unpacked folders of an interrupted run. Safe because only one stpkg runs at a time.
  function clearStages() {
    for (const f of fs.readdirSync(ROOT)) if (f.startsWith('stage-')) fs.rmSync(path.join(ROOT, f), { recursive: true, force: true });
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
    clearStages();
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
      const previous = new Map([...unpacked.keys()].map((n) => [n, (readDb(n) || { files: [] }).files]));
      settle(unpacked, new Set([...previous.values()].flat()), outside);
      // Whose file is it? Checked for all packages before the first file is moved.
      const owner = new Map();
      for (const e of installed()) if (!unpacked.has(e.name)) for (const f of e.files) owner.set(f, e.name);
      const replaces = (n, other) => dependencyGroups(index.byName.get(n).Replaces).some((g) => g.includes(other));
      for (const [n, u] of unpacked) for (const [f] of [...u.files, ...u.links]) {
        const other = owner.get(f);
        if (other && !replaces(n, other) && !(unpacked.has(other) && replaces(other, n))) throw new Error(`${n} and ${other} both bring ${f}. Nothing was changed.`);
        if (!other || replaces(n, other)) owner.set(f, n);
      }
      // The same place as a file (or link) in one package and as a folder in another cannot work either.
      for (const [f, n] of owner) for (let d = path.posix.dirname(f); d !== '.'; d = path.posix.dirname(d))
        if (owner.has(d)) throw new Error(`${d} is a file in ${owner.get(d)} and a folder in ${n}. Nothing was changed.`);
      // On record before anything moves, so an interruption can be finished or removed (version null = unfinished).
      for (const [n, u] of unpacked) {
        const before = readDb(n), old = previous.get(n);
        writeDb({ name: n, version: null, needs: needs.get(n), requested: n === wanted || !!(before && before.requested), launchers: (before && before.launchers) || [], files: [...new Set([...old, ...[...u.files, ...u.links].map((f) => f[0])])] });
      }
      // Files the new versions no longer have go first: a folder may have become a link or a file.
      for (const [n] of unpacked) deleteFiles(previous.get(n).filter((f) => !owner.has(f)));
      for (const [n, u] of unpacked) {
        for (const [rel, mode, name] of u.files) if (owner.get(rel) === n) place(path.join(stage, n, name), rel, mode);
        for (const [rel, target] of u.links) {
          if (owner.get(rel) !== n) continue;
          const dest = realPlace(rel, true);
          clear(dest);
          fs.symlinkSync(linkText(rel, target), dest);
        }
        const files = [...u.files, ...u.links].map((f) => f[0]).filter((f) => owner.get(f) === n);
        if (u.scripts.length) scripts.push(n);
        writeDb({ ...readDb(n), version: index.byName.get(n).Version, files });
      }
    } catch (e) {
      throw /Nothing was changed/.test(e.message) ? e : new Error(`${e.message}. NOT FINISHED: 'stpkg remove ${wanted}' cleans up, installing again retries.`);
    } finally { fs.rmSync(stage, { recursive: true, force: true }); }
    fs.rmSync(cache, { recursive: true, force: true });
    if (scripts.length) log(`note: install scripts not run for: ${scripts.join(', ')}`);
    if (outside.length) log(`note: links leading out of the package folder were left out: ${outside.join(', ')}`);

    // Only the package that was asked for gets commands; its dependencies stay out of PATH.
    const entry = readDb(wanted);
    const programs = entry.files.filter((f) => /^bin\/[^/]+$/.test(f)).map((f) => f.slice(4)).filter((p) => fs.existsSync(path.join(USR, 'bin', p)));
    const refused = [];
    entry.requested = true;
    const earlier = entry.launchers;
    entry.launchers = [...new Set([...earlier, ...programs])];
    writeDb(entry);                       // on record first, for the same reason as the files
    entry.launchers = programs.filter((p) => writeLauncher(p, wanted) || (refused.push(p), false));
    deleteLaunchers(earlier.filter((p) => !entry.launchers.includes(p)), wanted);
    writeDb(entry);
    const unusable = refused.filter((p) => !fs.lstatSync(path.join(BIN, p), { throwIfNoEntry: false }));
    const kept = refused.filter((p) => !unusable.includes(p));
    if (kept.length) log(`kept the existing: ${kept.join(', ')} (already in ${BIN}, not from this package; the new one is under ${path.join(USR, 'bin')})`);
    if (unusable.length) log(`no command for: ${JSON.stringify(unusable)} (unsafe name)`);
    if (!entry.launchers.length) { log(`${wanted} is unpacked; it brings no new command.`); return true; }
    if (startOnce(entry.launchers.includes(wanted) ? wanted : entry.launchers[0], entry.launchers)) return true;
    // P28: what does not run must not sit on PATH and look installed.
    deleteLaunchers(entry.launchers, wanted);
    entry.launchers = [];
    writeDb(entry);
    log(`its commands were taken off PATH. The files are in ${USR}; 'stpkg remove ${wanted}' deletes them.`);
    return false;
  }

  function startOnce(program, launchers) {
    const run = spawnSync(SHELL, [path.join(BIN, program), '--version'], { encoding: 'utf8', timeout: 20000, input: '' });
    const text = `${run.stdout || ''}${run.stderr || ''}`.trim();
    const why = whyNotStarted(run);
    if (why) { log(`UNPACKED, BUT ${program} DOES NOT RUN: ${why}. ${text.slice(0, 400)}`); return false; }
    const untried = launchers.filter((p) => p !== program);
    log(`installed: ${program}${untried.length ? ` (also there, not tried: ${untried.join(', ')})` : ''}. ${program} started: ${text.split('\n')[0].slice(0, 120) || '(no output)'}`);
    return true;
  }

  function deleteFiles(files) {
    const folders = new Set();
    for (const rel of files) {
      const file = realPlace(rel, false);
      if (!file) continue;
      fs.rmSync(file, { force: true });
      for (let d = path.posix.dirname(rel); d !== '.'; d = path.posix.dirname(d)) folders.add(d);
    }
    for (const d of [...folders].sort((a, b) => b.length - a.length)) {
      const folder = realPlace(d, false);
      if (!folder || !(fs.lstatSync(folder, { throwIfNoEntry: false }) || { isDirectory: () => false }).isDirectory()) continue;
      try { fs.rmdirSync(folder); } catch (e) { if (!['ENOTEMPTY', 'ENOENT', 'EEXIST'].includes(e.code)) throw e; }
    }
  }

  // Removes a requested package and every dependency no other requested package still needs.
  function remove(name) {
    const entry = PACKAGE_NAME.test(name) ? readDb(name) : null;
    if (!entry) return false;
    clearStages();
    const all = new Map(installed().map((e) => [e.name, e]));
    const keep = new Set(), queue = [...all.values()].filter((e) => e.requested && e.name !== name).map((e) => e.name);
    while (queue.length) { const n = queue.pop(); if (!keep.has(n) && all.has(n)) { keep.add(n); queue.push(...all.get(n).needs); } }
    const going = [...all.values()].filter((e) => !keep.has(e.name)).sort((a, b) => (a.name === name) - (b.name === name));   // the named one last: if interrupted, `remove` can be repeated
    const keptFiles = new Set([...keep].flatMap((n) => all.get(n).files));
    deleteLaunchers(entry.launchers, name);
    for (const e of going) { deleteFiles(e.files.filter((f) => !keptFiles.has(f))); fs.rmSync(dbFile(e.name)); }
    if (keep.has(name)) {
      entry.requested = false; entry.launchers = [];
      writeDb(entry);
      log(`${name}: commands removed; the package stays, another one needs it`);
    }
    log(`removed ${going.length} package(s)${going.length ? ': ' + going.map((e) => e.name).join(', ') : ''}`);
    return true;
  }

  return { install: locked(install), remove: locked(remove), installed, plan: async (name) => describe(await makePlan(name)) };
}

module.exports = { create, whyNotStarted, parseIndex, closure, dependencyGroups };
