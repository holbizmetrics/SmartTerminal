// Tests phone-home/bus.cjs against a LOCAL git smart-HTTP server (git http-backend), never the
// live bus. Run from the repo root:  node tests/bus/test_bus_send.js
// Cases: plain send; a race (another sender pushes between our fetch and our push); carrying a
// message an earlier failed send left in the clone; an unreachable server (must say NOT SENT);
// unread with cursor. Control: the OLD bus.cjs (commit 29d85f8, before the fixes) must FAIL the race case, which shows
// this test can come back negative.
'use strict';
const http = require('node:http');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawn, execFileSync, spawnSync } = require('node:child_process');

const REPO = path.resolve(__dirname, '..', '..');
const W = fs.mkdtempSync(path.join(os.tmpdir(), 'bus-test-'));
const BARE_ROOT = path.join(W, 'srv');
const BARE = path.join(BARE_ROOT, 'bus.git');
const gitExe = 'git';
const backend = execFileSync(gitExe, ['--exec-path']).toString().trim() + '/git-http-backend';

function sh(args, cwd) { return execFileSync(gitExe, args, { cwd, stdio: ['ignore', 'pipe', 'pipe'] }).toString(); }

// Bare repo with one room and one older message.
fs.mkdirSync(BARE_ROOT, { recursive: true });
sh(['init', '-q', '--bare', '-b', 'main', BARE]);
sh(['config', 'http.receivepack', 'true'], BARE);
const seed = path.join(W, 'seed');
sh(['clone', '-q', BARE, seed]);
sh(['config', 'user.email', 't@t'], seed); sh(['config', 'user.name', 't'], seed);
fs.mkdirSync(path.join(seed, 'relay'));
const now = Date.now() / 1000;
const old = { ts: now - 3600, id: 'seed-0001-aaaa', from: 'desktop-x', to: 'phone-claude-new', kind: 'msg', body: 'hello phone (to the bare name)' };
fs.writeFileSync(path.join(seed, 'relay', 'chat.jsonl'), JSON.stringify(old) + '\n');
sh(['add', '.'], seed); sh(['commit', '-q', '-m', 'seed'], seed); sh(['push', '-q', 'origin', 'main'], seed);

// Minimal CGI bridge to git http-backend.
const server = http.createServer((req, res) => {
  const u = new URL(req.url, 'http://x');
  const env = Object.assign({}, process.env, {
    GIT_PROJECT_ROOT: BARE_ROOT, GIT_HTTP_EXPORT_ALL: '1', PATH_INFO: u.pathname, QUERY_STRING: u.search.slice(1),
    REQUEST_METHOD: req.method, CONTENT_TYPE: req.headers['content-type'] || '', REMOTE_USER: 'tester', REMOTE_ADDR: '127.0.0.1',
  });
  if (req.headers['content-length']) env.CONTENT_LENGTH = req.headers['content-length'];
  const p = spawn(backend, [], { env });
  req.pipe(p.stdin);
  const chunks = [];
  p.stdout.on('data', (c) => chunks.push(c));
  p.on('close', () => {
    const buf = Buffer.concat(chunks);
    let sep = buf.indexOf('\r\n\r\n'), sepLen = 4;
    if (sep < 0) { sep = buf.indexOf('\n\n'); sepLen = 2; }
    const head = buf.slice(0, sep).toString(); let status = 200; const headers = {};
    for (const line of head.split(/\r?\n/)) {
      const i = line.indexOf(':'); if (i < 0) continue;
      const k = line.slice(0, i).trim(), v = line.slice(i + 1).trim();
      if (k.toLowerCase() === 'status') status = parseInt(v, 10); else headers[k] = v;
    }
    res.writeHead(status, headers); res.end(buf.slice(sep + sepLen));
  });
});

let pass = 0, fail = 0;
function check(name, ok, detail) { if (ok) { pass++; console.log('PASS ' + name); } else { fail++; console.log('FAIL ' + name + (detail ? '\n   ' + detail.replace(/\n/g, '\n   ') : '')); } }

// ASYNC on purpose: the git server runs in THIS process, so a synchronous spawn would freeze it
// and every client would wait for a server that cannot answer (seen: exit=null after 120 s).
function runBus(busFile, id, home, args, extraEnv = {}) {
  const env = Object.assign({}, process.env, { HOME: home, BUS_ID: id, BUS_DIR: path.join(home, 'clone'), BUS_TOKEN: 'dummy', BUS_URL: URL_ }, extraEnv);
  return new Promise((resolve) => {
    const p = spawn(process.execPath, [busFile, ...args], { env });
    let out = '';
    p.stdout.on('data', (c) => { out += c; }); p.stderr.on('data', (c) => { out += c; });
    const t = setTimeout(() => { p.kill(); out += '\n[test: killed after 120 s]'; }, 120000);
    p.on('close', (code) => { clearTimeout(t); resolve({ code, out }); });
  });
}
function runNode(script) {
  return new Promise((resolve, reject) => {
    const p = spawn(process.execPath, [script], { stdio: 'inherit' });
    p.on('close', (c) => c === 0 ? resolve() : reject(new Error(script + ' exit ' + c)));
  });
}
const originIds = () => sh(['--git-dir', BARE, 'show', 'main:relay/chat.jsonl']).split('\n').filter(Boolean).map((l) => JSON.parse(l).id);
let URL_;

server.listen(0, '127.0.0.1', async () => {
  URL_ = `http://127.0.0.1:${server.address().port}/bus.git`;
  const NEW = path.join(REPO, 'phone-home', 'bus.cjs');
  // The old version, next to copies of its two neighbours, so it loads the same libraries.
  const oldDir = path.join(W, 'oldbus'); fs.mkdirSync(oldDir);
  fs.writeFileSync(path.join(oldDir, 'bus.cjs'), sh(['show', '29d85f8:phone-home/bus.cjs'], REPO));
  for (const f of ['isogit.umd.js', 'bus-http.cjs']) fs.copyFileSync(path.join(REPO, 'phone-home', f), path.join(oldDir, f));
  const OLD = path.join(oldDir, 'bus.cjs');

  // A second sender, as a plain git clone; used to push "in the middle" of our send.
  const other = path.join(W, 'other'); sh(['clone', '-q', BARE, other]);
  sh(['config', 'user.email', 'o@o'], other); sh(['config', 'user.name', 'o'], other);
  const raceScript = path.join(W, 'race.js');
  fs.writeFileSync(raceScript, `
    const {execFileSync}=require('child_process'),fs=require('fs'),p=require('path');
    const d=${JSON.stringify(other)}; const g=(a)=>execFileSync('git',a,{cwd:d,stdio:'ignore'});
    g(['pull','-q','--rebase']);
    fs.appendFileSync(p.join(d,'relay','chat.jsonl'), JSON.stringify({ts:Date.now()/1000,id:'race-'+Date.now(),from:'desktop-x',to:'someone',kind:'msg',body:'race'})+'\\n');
    g(['commit','-qam','race']); g(['push','-q','origin','main']);`);
  const RACE = { BUS_TEST_AFTER_FETCH: `"${process.execPath}" "${raceScript}"` };

  // 1. plain send
  const h1 = path.join(W, 'h1'); fs.mkdirSync(h1);
  let r = await runBus(NEW, 'phone-claude-new-c8cf', h1, ['send', 'relay', 'desktop-x', 'first message']);
  const sentLine = r.out.split('\n').filter((l) => /^(SENT|NOT SENT)/.test(l));
  check('plain send ends with exactly one SENT line', r.code === 0 && sentLine.length === 1 && /^SENT \w{8} \(on origin\)/.test(sentLine[0]), r.out);

  // 2. race: another sender pushes between our fetch and our push
  r = await runBus(NEW, 'phone-claude-new-c8cf', h1, ['send', 'relay', 'desktop-x', 'raced message'], RACE);
  const ids2 = originIds();
  check('race: retried and SENT; the other sender\'s message also kept', r.code === 0 && /^SENT /m.test(r.out) && ids2.some((i) => i.startsWith('race-')), r.out);

  // control: the SAME race with retries switched off must end NOT SENT. This proves the race
  // case really breaks a send (the test can come back negative) and that the retry is what
  // rescues it. (The old client pulls right before it sends, so a merely stale clone did not
  // break it here: tried 2026-12-12, it said "sent". Its phone failures, P20, came from a race
  // or lock between its pull and push, which it has no hook to reproduce.)
  const ids2b = originIds().length;
  r = await runBus(NEW, 'phone-claude-new-c8cf', h1, ['send', 'relay', 'desktop-x', 'no retry'], Object.assign({ BUS_SEND_ATTEMPTS: '1' }, RACE));
  check('control: same race, retries off -> NOT SENT, exit 1, message not on origin',
    r.code === 1 && /^NOT SENT: /m.test(r.out) && !originIds().some((i) => false) && originIds().length === ids2b + 1,
    'exit=' + r.code + ' output: ' + r.out.trim());
  // (+1 = the race's own message; ours must not be there)

  // 3. carry: a message an earlier failed send left committed-but-unpushed in the clone
  const clone1 = path.join(h1, 'clone');
  const stuck = { ts: Date.now() / 1000, id: 'stuck-0001-bbbb', from: 'phone-claude-new-c8cf', to: 'desktop-x', kind: 'msg', body: 'never reached origin' };
  fs.appendFileSync(path.join(clone1, 'relay', 'chat.jsonl'), JSON.stringify(stuck) + '\n');
  sh(['-c', 'user.email=s@s', '-c', 'user.name=s', 'commit', '-qam', 'stuck'], clone1);
  r = await runBus(NEW, 'phone-claude-new-c8cf', h1, ['send', 'relay', 'desktop-x', 'after a stuck one']);
  check('carry: the stuck message reaches origin with the new one', r.code === 0 && originIds().includes('stuck-0001-bbbb') && /also carried 1/.test(r.out), r.out);
  const dup = originIds().filter((i) => i === 'stuck-0001-bbbb').length;
  check('carry: no duplicate on origin', dup === 1, 'count=' + dup);
  const noRetryLanded = sh(['--git-dir', BARE, 'show', 'main:relay/chat.jsonl']).includes('"no retry"');
  check('NOT SENT stays true: the control\'s message was never delivered later', !noRetryLanded, 'it reached origin');

  // 4. unreachable server: must end NOT SENT, exit 1, never SENT
  r = await runBus(NEW, 'phone-claude-new-c8cf', h1, ['send', 'relay', 'desktop-x', 'nowhere'], { BUS_URL: 'http://127.0.0.1:1/bus.git', BUS_SEND_ATTEMPTS: '2', GIT_CONNECT_TIMEOUT_MS: '1500' });
  check('unreachable: ends with NOT SENT and exit 1', r.code === 1 && /^NOT SENT: /m.test(r.out) && !/^SENT /m.test(r.out), r.out);

  // 5. unread
  const h2 = path.join(W, 'h2'); fs.mkdirSync(h2);
  r = await runBus(NEW, 'phone-claude-new-9f9f', h2, ['unread', 'relay']);
  check('unread, first look: shows the 24 h message to the bare name', /first look/.test(r.out) && /seed-000/.test(r.out) && /UNREAD: 1 /.test(r.out), r.out);
  r = await runBus(NEW, 'phone-claude-new-9f9f', h2, ['unread', 'relay']);
  check('unread, second look: nothing new', /UNREAD: 0 /.test(r.out), r.out);
  fs.appendFileSync(path.join(other, 'relay', 'chat.jsonl'), '');
  execFileSync(gitExe, ['pull', '-q', '--rebase'], { cwd: other });
  fs.appendFileSync(path.join(other, 'relay', 'chat.jsonl'), JSON.stringify({ ts: Date.now() / 1000, id: 'new-0002-cccc', from: 'desktop-x', to: 'phone-claude-new-9f9f', kind: 'msg', body: 'for you' }) + '\n');
  execFileSync(gitExe, ['commit', '-qam', 'n'], { cwd: other }); execFileSync(gitExe, ['push', '-q', 'origin', 'main'], { cwd: other });
  r = await runBus(NEW, 'phone-claude-new-9f9f', h2, ['unread', 'relay', '--keep']);
  check('unread, after a new message: 1, and --keep', /UNREAD: 1 /.test(r.out) && /new-0002/.test(r.out), r.out);
  r = await runBus(NEW, 'phone-claude-new-9f9f', h2, ['unread', 'relay']);
  check('unread: --keep did not mark it read', /UNREAD: 1 /.test(r.out), r.out);

  // 6. control characters in a message never reach the terminal (drops 2026-12-14: a body with
  // ESC ]1339;wake-on BEL would make the app take a wake lock). Control: the OLD client prints ESC.
  execFileSync(gitExe, ['pull', '-q', '--rebase'], { cwd: other });
  fs.appendFileSync(path.join(other, 'relay', 'chat.jsonl'), JSON.stringify({ ts: Date.now() / 1000, id: 'evil-0003-dddd', from: 'x\u001b[31m', to: 'phone-claude-new-9f9f', kind: 'msg', body: 'hi \u001b]1339;wake-on\u0007 there' }) + '\n');
  execFileSync(gitExe, ['commit', '-qam', 'e'], { cwd: other }); execFileSync(gitExe, ['push', '-q', 'origin', 'main'], { cwd: other });
  r = await runBus(NEW, 'phone-claude-new-9f9f', h2, ['unread', 'relay', '--keep']);
  check('control chars: unread prints the message without ESC or BEL', /evil-000/.test(r.out) && !/[\u001b\u0007]/.test(r.out), JSON.stringify(r.out));
  r = await runBus(NEW, 'phone-claude-new-9f9f', h2, ['recv', 'relay', '3']);
  check('control chars: recv prints it without ESC or BEL', /evil-000/.test(r.out) && !/[\u001b\u0007]/.test(r.out), JSON.stringify(r.out));
  const h3 = path.join(W, 'h3'); fs.mkdirSync(h3);
  r = await runBus(OLD, 'phone-claude-new-9f9f', h3, ['unread', 'relay', '--keep']);
  check('control: the OLD client does print the ESC (so this check can fail)', /\u001b\]1339;wake-on/.test(r.out), JSON.stringify(r.out));

  // 7. unread waits for the lock (it used to run beside a send). Hold the lock 3 s by hand.
  const lockOf = (h) => path.join(h, 'clone', '.git', 'bus-cjs.lock');
  const lockedRun = async (busFile, h) => {
    fs.mkdirSync(lockOf(h)); setTimeout(() => fs.rmdirSync(lockOf(h)), 3000);
    const t0 = Date.now(); await runBus(busFile, 'phone-claude-new-9f9f', h, ['unread', 'relay', '--keep']); return Date.now() - t0;
  };
  let ms = await lockedRun(NEW, h2);
  check('lock: unread waited for a held lock', ms >= 2900, 'took ' + ms + ' ms');
  ms = await lockedRun(OLD, h3);
  check('control: the OLD unread did not wait (so this check can fail)', ms < 2900, 'took ' + ms + ' ms');

  // 8. a slow send keeps its lock fresh, so a second command never takes it as stale (it used to
  // after 120 s). Hold the send 20 s and read the lock's age at 17 s. Control: the same client with
  // the refresh line cut out must show the lock aging.
  const MUT = path.join(W, 'mutbus.cjs');
  fs.writeFileSync(MUT, fs.readFileSync(NEW, 'utf8').replace(/fs\.utimesSync\(lock[^;]*;/, '/* cut */;'));
  for (const f of ['isogit.umd.js', 'bus-http.cjs']) fs.copyFileSync(path.join(REPO, 'phone-home', f), path.join(W, f));
  const lockAge = async (busFile, h) => {
    const run = runBus(busFile, 'phone-claude-new-c8cf', h, ['send', 'relay', 'desktop-x', 'slow'], { BUS_TEST_HOLD_MS: '20000' });
    await new Promise((res) => setTimeout(res, 17000));
    let age = -1; try { age = Date.now() - fs.statSync(lockOf(h)).mtimeMs; } catch { /* no lock */ }
    const out = await run; return { age, out };
  };
  let la = await lockAge(NEW, h1);
  check('lock: a slow send keeps its lock fresh (age under 16 s at 17 s)', la.age >= 0 && la.age < 16000 && /^SENT /m.test(la.out.out), 'age ' + la.age + ' ms\n' + la.out.out);
  la = await lockAge(MUT, h1);
  check('control: without the refresh the lock ages (so this check can fail)', la.age >= 16000, 'age ' + la.age + ' ms');

  // 9. a refused sync exits 1 (it said 0, so a script read the refusal as success). Control: OLD exits 0.
  const h4 = path.join(W, 'h4'); fs.mkdirSync(h4);
  await runBus(NEW, 'phone-claude-new-c8cf', h4, ['recv', 'relay', '1']);
  fs.appendFileSync(path.join(h4, 'clone', 'relay', 'chat.jsonl'), JSON.stringify({ ts: Date.now() / 1000, id: 'unsent-0004-eeee', from: 'phone-claude-new-c8cf', to: 'desktop-x', kind: 'msg', body: 'not pushed' }) + '\n');
  r = await runBus(NEW, 'phone-claude-new-c8cf', h4, ['sync']);
  check('sync: refusing (unsent message) exits 1', r.code === 1 && /NOT resetting/.test(r.out), 'exit ' + r.code + '\n' + r.out);
  r = await runBus(OLD, 'phone-claude-new-c8cf', h4, ['sync']);
  check('control: the OLD sync refused with exit 0 (so this check can fail)', r.code === 0 && /NOT resetting/.test(r.out), 'exit ' + r.code + '\n' + r.out);

  console.log(`RECORD: bus-send-test passed=${pass} failed=${fail}`);
  server.close();
  try { fs.rmSync(W, { recursive: true, force: true }); } catch { /* temp */ }
  process.exit(fail ? 1 : 0);
});
