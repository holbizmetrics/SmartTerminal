// Tests phone-home/stpkg.js + stpkg-termux.js on the desktop against a made-up Termux repository
// served from this machine. Every refusal below is a case where the installer must say no.
//   node tests/stpkg/test_stpkg_termux.js        STPKG_PYTHON=<file> uses that Python to unpack
//                                                STPKG_SRC=<folder> tests the stpkg*.js in there instead
const fs = require('fs'), path = require('path'), os = require('os'), http = require('http');
const { spawn, execFileSync, execSync } = require('child_process');
const REPO = path.resolve(__dirname, '../..');
const SRC = process.env.STPKG_SRC || path.join(REPO, 'phone-home');
const W = fs.mkdtempSync(path.join(os.tmpdir(), 'stpkg-test-')), WEB = path.join(W, 'web');
fs.mkdirSync(WEB);
const python = execFileSync('python', ['-c', 'import sys; print(sys.executable)']).toString().trim();
execFileSync(python, [path.join(__dirname, 'make_repo.py'), WEB]);
const sh = process.platform === 'win32' ? execSync('where sh').toString().split(/\r?\n/)[0] : '/bin/sh';

// A copy of stpkg with two extra short-list entries: one program that starts, one that cannot.
const APP = path.join(W, 'app'); fs.mkdirSync(APP);
fs.copyFileSync(path.join(SRC, 'stpkg-termux.js'), path.join(APP, 'stpkg-termux.js'));
fs.copyFileSync(process.execPath, path.join(WEB, 'good.exe'));
fs.writeFileSync(path.join(WEB, 'bad.exe'), 'not a program');

let pass = 0, fail = 0;
const check = (name, ok, detail) => { ok ? pass++ : fail++; console.log((ok ? 'PASS ' : 'FAIL ') + name + (ok ? '' : '\n   ' + String(detail).replace(/\n/g, '\n   '))); };
let requests = [];
const server = http.createServer((req, res) => {
  requests.push(req.url);
  const file = path.join(WEB, decodeURIComponent(req.url));
  if (!fs.existsSync(file)) { res.writeHead(404); return res.end(); }
  fs.createReadStream(file).pipe(res);
});
server.listen(0, '127.0.0.1', async () => {
  const base = `http://127.0.0.1:${server.address().port}`;
  const source = fs.readFileSync(path.join(SRC, 'stpkg.js'), 'utf8');
  fs.writeFileSync(path.join(APP, 'stpkg.js'), source.replace('const REGISTRY = {', `const REGISTRY = {\n  good: { url: '${base}/good.exe', kind: 'binary', bins: ['good.exe'] },\n  bad: { url: '${base}/bad.exe', kind: 'binary', bins: ['bad.exe'] },`));
  const P = path.join(W, 'files'), usr = (f) => path.join(P, 'opt/termux/usr', f), bin = (f) => path.join(P, 'bin', f);
  const has = (f) => fs.lstatSync(f, { throwIfNoEntry: false }) !== undefined;
  fs.mkdirSync(path.join(P, 'bin'), { recursive: true });
  fs.writeFileSync(bin('taken'), 'the app\'s own program');
  const run = (cmd, args) => new Promise((resolve) => {
    const env = { ...process.env, STPKG_PREFIX: P, TMPDIR: path.join(P, 'tmp'), STPKG_TERMUX_REPO: base, STPKG_PYTHON: process.env.STPKG_PYTHON || python, STPKG_SH: sh };
    const p = spawn(cmd, args, { env, cwd: W }); let out = '';
    p.stdout.on('data', (d) => { out += d; }); p.stderr.on('data', (d) => { out += d; });
    p.on('close', (code) => resolve({ code, out }));
  });
  const stpkg = (...args) => run(process.execPath, [path.join(APP, 'stpkg.js'), ...args]);
  const tree = () => (fs.existsSync(path.join(P, 'opt/termux')) ? fs.readdirSync(path.join(P, 'opt/termux'), { recursive: true }).sort().join('\n') : '') + '|' + fs.readdirSync(path.join(P, 'bin')).sort();

  let r = await stpkg('plan', 'hello');
  check('plan: counts 3 packages, installs nothing', r.code === 0 && /3 packages in all, 3 to fetch/.test(r.out) && !has(usr('bin')), r.out);
  r = await stpkg('termux', 'hello');
  check('install: hello and its dependencies, started once', r.code === 0 && /installed: hello\. hello started: hello 1\.0 \[--version\]/.test(r.out), r.out);
  check('a library link works, and a Termux-absolute link points into our folder', fs.readFileSync(usr('lib/libshared.so'), 'utf8') === 'libshared.so.1.0' && fs.readFileSync(usr('lib/abs.so'), 'utf8') === 'libonly.so');
  check('a link leading out of the folder is left out and named', !has(usr('lib/out.so')) && /left out: lib\/out\.so/.test(r.out), r.out);
  check('an existing program in bin is kept, and said', fs.readFileSync(bin('taken'), 'utf8') === 'the app\'s own program' && /kept the existing: taken/.test(r.out), r.out);
  check('a dependency\'s program does not get on PATH; manuals are skipped', !has(bin('deptool')) && has(usr('bin/deptool')) && !has(usr('share/man')));
  check('an install script that was not run is named', /install scripts not run for: onlyhello/.test(r.out), r.out);
  r = await run(sh, [bin('hello'), 'a b']);
  check('launcher: passes arguments whole and sets the library path', /\[a b\] lib=\S*termux.usr.lib/.test(r.out), r.out);

  requests = [];
  r = await stpkg('termux', 'hello');
  check('second install downloads no package again', r.code === 0 && /0 to fetch/.test(r.out) && !requests.some((u) => u.endsWith('.deb')), r.out + requests);

  let before = tree();
  r = await stpkg('termux', 'needsbad');
  check('wrong checksum: refused, nothing changed', r.code === 1 && /sha256 mismatch for badhash/.test(r.out) && tree() === before, r.out);
  for (const [name, reason] of [['escape', /unsafe path/], ['foreign', /outside the Termux folder/]]) {
    r = await stpkg('termux', name);
    check(`${name}: a file outside the package folder is refused, nothing changed`, r.code === 1 && reason.test(r.out) && tree() === before && !has(path.join(P, 'evil.txt')) && !has(path.join(P, 'opt/evil.txt')), r.out);
  }
  r = await stpkg('termux', 'missingdep');
  check('a dependency missing from the index is an error', r.code === 1 && /needs 'nowhere'/.test(r.out) && tree() === before, r.out);
  r = await stpkg('termux', 'nosuchpackage');
  check('an unknown package is an error', r.code === 1 && /has no package 'nosuchpackage'/.test(r.out), r.out);

  for (const [name, reason] of [['broken', /could not be started/], ['killed', /killed by signal 31/]]) {
    r = await stpkg('termux', name);
    check(`${name}: does not run -> exit 1, never "installed", off PATH`, r.code === 1 && reason.test(r.out) && !/\] installed:/.test(r.out) && !has(bin(name)), r.out);
    await stpkg('remove', name);
  }

  await stpkg('termux', 'other');
  r = await stpkg('remove', 'hello');
  check('remove: hello and what only it needed go, the shared library stays', r.code === 0 && !has(bin('hello')) && !has(usr('bin/hello')) && !has(usr('lib/libonly.so')) && has(usr('lib/libshared.so.1.0')) && has(bin('other')) && has(bin('taken')), r.out + tree());
  r = await stpkg('remove', 'hello');
  check('remove: what is not installed is an error', r.code === 1 && /not installed by stpkg/.test(r.out), r.out);

  r = await stpkg('install', 'good');
  check('short list: a program that starts is installed', r.code === 0 && /installed good/.test(r.out) && has(bin('good.exe')), r.out);
  r = await stpkg('install', 'bad');
  check('short list: one that cannot start is taken off PATH, exit 1', r.code === 1 && /does not run here/.test(r.out) && !has(bin('bad.exe')), r.out);
  r = await stpkg('remove', 'good');
  check('short list: remove', r.code === 0 && !has(bin('good.exe')) && !has(path.join(P, 'opt/good')), r.out);


  // ---- attacks (Astra's review of bcf4657 left these questions open) ----
  fs.mkdirSync(path.join(P, 'home'));
  await stpkg('termux', 'chain1'); await stpkg('termux', 'chain2');
  // Read from the link itself: Windows refuses to write through it, so "nothing arrived" proves nothing here.
  const inner = fs.lstatSync(usr('top/l'), { throwIfNoEntry: false }) ? path.resolve(usr('top'), fs.readlinkSync(usr('top/l'))) : null;
  check('a link that leads out by way of another link is left out', has(usr('top/keep')) && inner === null, inner);
  r = await stpkg('termux', 'chain3');
  check('a link through a link cannot lead out: nothing written to files/home', fs.readdirSync(path.join(P, 'home')).length === 0, r.out + fs.readdirSync(path.join(P, 'home')));
  const removed = []; for (const n of ['chain3', 'chain2', 'chain1']) removed.push((await stpkg('remove', n)).code);
  check('... and all three can be removed again', removed.join() === '0,0,0' && !has(usr('top')) && !has(usr('a')), removed + tree());

  r = await stpkg('termux', 'wantsevil');
  check('a package named ../../evil is not accepted', r.code === 1 && !has(path.join(P, 'opt/evil.json')), r.out);

  await stpkg('termux', 'inject');
  if (has(bin('$(touch pwned1)'))) await run(sh, [bin('$(touch pwned1)')]);
  await stpkg('termux', 'inject2');
  check('a program or interpreter name cannot smuggle in a shell command', !has(path.join(W, 'pwned1')) && !has(path.join(W, 'pwned2')) && !has(bin('$(touch pwned1)')) && !has(bin('inject2')) && has(bin('inject')), fs.readdirSync(W) + ' | ' + fs.readdirSync(path.join(P, 'bin')));
  await stpkg('remove', 'inject'); await stpkg('remove', 'inject2');

  await stpkg('termux', 'same1');
  r = await stpkg('termux', 'same2');
  const same = await run(sh, [bin('same')]);
  check('a second package cannot replace the first one\'s program', r.code === 1 && /hello 1\.0/.test(same.out), r.out + same.out);
  await stpkg('remove', 'same2');
  check('... and removing the second leaves the first one\'s program', has(bin('same')));
  await stpkg('remove', 'same1');

  await stpkg('termux', 'dirpkg'); before = tree();
  r = await stpkg('termux', 'filepkg');
  check('a file where another package has a folder: refused, nothing changed', r.code === 1 && /Nothing was changed/.test(r.out) && tree() === before, r.out);
  await stpkg('remove', 'dirpkg');

  // Same place under two names, and links that were left out (Linux session, 341c3d0e: 9a, 9b, 9c)
  await stpkg('termux', 'haslink'); before = tree();
  r = await stpkg('termux', 'vialink');
  check('two names for one place are seen as one: refused, nothing changed', r.code === 1 && /both bring share\/real\/f/.test(r.out) && tree() === before && fs.readFileSync(usr('share/real/f'), 'utf8') === 'mine', r.out);
  await stpkg('termux', 'vialink2'); await stpkg('remove', 'haslink');
  r = await stpkg('remove', 'vialink2');
  check('a file placed through a link is found again after the link is gone', r.code === 0 && !has(usr('share/real')), r.out + tree());
  await stpkg('termux', 'leftout'); await stpkg('termux', 'foldery');
  r = await stpkg('remove', 'leftout');
  check('a link that was left out does not block remove, nor touch another package', r.code === 0 && has(usr('share/x/f')) && !has(usr('lib/leftout.so')), r.out);
  await stpkg('remove', 'foldery');

  await stpkg('termux', 'turns');
  await stpkg('termux', 'taker');
  execFileSync(python, [path.join(__dirname, 'make_repo.py'), WEB, 'second']);
  r = await stpkg('termux', 'taker');
  check('an update that moves a file to another package keeps the file', r.code === 0 && has(usr('lib/moved.so')) && has(usr('lib/taker.so')), r.out);
  await stpkg('remove', 'taker');
  r = await stpkg('termux', 'turns');
  check('an update may turn its own folder into a file', r.code === 0 && fs.lstatSync(usr('share/turn')).isFile(), r.out);
  await stpkg('remove', 'turns');

  // Interruption: a copy of the installer that is killed after the second file was moved into place.
  const installer = path.join(APP, 'stpkg-termux.js'), whole = fs.readFileSync(installer, 'utf8'), MOVE = 'fs.renameSync(source, dest);';
  if (whole.split(MOVE).length !== 2) throw new Error('the test cannot find the one place where files are moved');
  const interrupt = async () => {
    fs.writeFileSync(installer, whole.replace(MOVE, MOVE + " if ((globalThis.moved = (globalThis.moved || 0) + 1) === 2) { process.kill(process.pid, 'SIGKILL'); while (true); }"));
    const killed = await stpkg('termux', 'hello');
    fs.writeFileSync(installer, whole);
    return killed;
  };
  await stpkg('remove', 'other');
  const clean = tree();
  r = await interrupt();
  check('(the interruption really left something half done)', r.code !== 0 && tree() !== clean, r.out);
  r = await stpkg('remove', 'hello');
  check('killed while moving files: remove cleans up everything', r.code === 0 && tree() === clean, r.out + '\nLEFT: ' + tree());
  await interrupt();
  r = await stpkg('termux', 'hello');
  check('killed while moving files: installing again finishes, no leftovers', r.code === 0 && /installed: hello/.test(r.out) && !/stage-/.test(tree()), r.out + tree());

  const lock = path.join(P, 'opt/termux/lock');
  fs.writeFileSync(lock, `${process.pid} ?\n`);
  r = await stpkg('remove', 'hello');
  check('a second stpkg at the same time is refused', r.code === 1 && /another stpkg/.test(r.out) && has(bin('hello')), r.out);
  fs.writeFileSync(lock, String(process.pid));       // cut off while it was written
  r = await stpkg('termux', 'hello');
  check('a half-written lock does not block, whatever number it holds', r.code === 0, r.out);
  if (fs.existsSync('/proc/self/stat')) {
    fs.writeFileSync(lock, `${process.pid} 1\n`);
    r = await stpkg('termux', 'hello');
    check('a process number that was given out again does not block', r.code === 0, r.out);
  } else console.log('NOT RUN here: a process number that was given out again (needs /proc)');
  fs.writeFileSync(lock, '999999999 1\n');
  r = await stpkg('remove', 'hello');
  check('a lock left by a dead stpkg does not block', r.code === 0 && !has(bin('hello')), r.out);

  fs.writeFileSync(bin('good.exe'), 'the app\'s own program');
  r = await stpkg('install', 'good');
  check('short list: an existing program that stpkg did not put there is kept', r.code === 1 && fs.lstatSync(bin('good.exe')).isFile() && fs.readFileSync(bin('good.exe'), 'utf8') === 'the app\'s own program', r.out);

  // What a shell or Android reports; Linux gives 127 where Windows gives an error (Astra, 4a27da3d).
  const { whyNotStarted } = require(path.join(APP, 'stpkg-termux.js'));
  const why = (o) => (whyNotStarted ? !!whyNotStarted({ status: 0, signal: null, stdout: '', stderr: '', ...o }) : 'no such function');
  const verdicts = [{ status: 127 }, { status: 126 }, { status: 159 }, { status: null, signal: 'SIGSYS' }, { status: 1, stderr: 'CANNOT LINK EXECUTABLE' }, { status: 1 }, { status: 2 }, { status: 255 }, { status: null, signal: 'SIGTERM', error: { code: 'ETIMEDOUT', message: 'x' } }].map(why);
  check('126, 127, signals and linker errors = not started; other exit codes and still-running = started', JSON.stringify(verdicts) === JSON.stringify([true, true, true, true, true, false, false, false, false]), JSON.stringify(verdicts));

  server.close();
  fs.rmSync(W, { recursive: true, force: true });
  console.log(`RECORD: stpkg-termux passed=${pass} failed=${fail}`);
  process.exit(fail ? 1 : 0);
});
