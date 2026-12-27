// Tests phone-home/stpkg.js + stpkg-termux.js on the desktop against a made-up Termux repository
// served from this machine. Every refusal below is a case where the installer must say no.
//   node tests/stpkg/test_stpkg_termux.js        STPKG_PYTHON=<file> uses that Python to unpack
const fs = require('fs'), path = require('path'), os = require('os'), http = require('http');
const { spawn, execFileSync, execSync } = require('child_process');
const REPO = path.resolve(__dirname, '../..');
const W = fs.mkdtempSync(path.join(os.tmpdir(), 'stpkg-test-')), WEB = path.join(W, 'web');
fs.mkdirSync(WEB);
const python = execFileSync('python', ['-c', 'import sys; print(sys.executable)']).toString().trim();
execFileSync(python, [path.join(__dirname, 'make_repo.py'), WEB]);
const sh = process.platform === 'win32' ? execSync('where sh').toString().split(/\r?\n/)[0] : '/bin/sh';

// A copy of stpkg with two extra short-list entries: one program that starts, one that cannot.
const APP = path.join(W, 'app'); fs.mkdirSync(APP);
fs.copyFileSync(path.join(REPO, 'phone-home/stpkg-termux.js'), path.join(APP, 'stpkg-termux.js'));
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
  const source = fs.readFileSync(path.join(REPO, 'phone-home/stpkg.js'), 'utf8');
  fs.writeFileSync(path.join(APP, 'stpkg.js'), source.replace('const REGISTRY = {', `const REGISTRY = {\n  good: { url: '${base}/good.exe', kind: 'binary', bins: ['good.exe'] },\n  bad: { url: '${base}/bad.exe', kind: 'binary', bins: ['bad.exe'] },`));
  const P = path.join(W, 'files'), usr = (f) => path.join(P, 'opt/termux/usr', f), bin = (f) => path.join(P, 'bin', f);
  const has = (f) => fs.lstatSync(f, { throwIfNoEntry: false }) !== undefined;
  fs.mkdirSync(path.join(P, 'bin'), { recursive: true });
  fs.writeFileSync(bin('taken'), 'the app\'s own program');
  const run = (cmd, args) => new Promise((resolve) => {
    const env = { ...process.env, STPKG_PREFIX: P, TMPDIR: path.join(P, 'tmp'), STPKG_TERMUX_REPO: base, STPKG_PYTHON: process.env.STPKG_PYTHON || python, STPKG_SH: sh };
    const p = spawn(cmd, args, { env }); let out = '';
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

  server.close();
  fs.rmSync(W, { recursive: true, force: true });
  console.log(`RECORD: stpkg-termux passed=${pass} failed=${fail}`);
  process.exit(fail ? 1 : 0);
});
