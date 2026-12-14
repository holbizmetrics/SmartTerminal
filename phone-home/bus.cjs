#!/usr/bin/env node
// bus — SmartTerminal client for the securedchat git-file bus, in pure node
// (isomorphic-git + our zero-dep http adapter). No git binary, no Python: the
// phone reads and writes the SAME append-only JSONL rooms your laptop/linux
// sessions use, so it's a first-class fleet node.
//
// Bus shape (matched to the live repo): rooms are top-level dirs, each with an
// append-only chat.jsonl of {ts, id, from, to, kind, body[, sig, sig_alg]}.
// The `sig` is OPTIONAL (unsigned messages exist on the bus today); this client
// sends unsigned (the phone has no ssh-keygen: wishlist P21).
//
// Auth: a fine-grained GitHub PAT scoped to ONLY the bus repo (Contents R/W),
// read from $BUS_TOKEN or ~/.bus-token (mode 600). Never hard-coded.
//
// 2026-12-12 (wishlist P20; cross-pollination T1-T3 from deterministic-terminal):
//  - `send` finishes on its own: fetch, carry over this clone's messages that never
//    reached origin, reset to origin, append, commit, push; retried on any failure
//    (another sender won the race, a git lock held by a watcher, the network).
//    It ALWAYS ends with exactly one line: `SENT <id8> (on origin)` after it read the
//    message back from origin, or `NOT SENT: <reason>`.
//  - `unread` shows what is new for this identity since the last look, with the same
//    per-(room, identity) cursor file the python CLI uses.
'use strict';
globalThis.self = globalThis; // isogit UMD bundle targets browser `self`
const path = require('node:path');
const fs = require('node:fs');
const crypto = require('node:crypto');
const git = require(path.join(__dirname, 'isogit.umd.js'));
const http = require(path.join(__dirname, 'bus-http.cjs'));

const HOME = process.env.HOME || __dirname;
const URL_ = process.env.BUS_URL || 'https://github.com/holbizmetrics/securedchat-bus.git';
const DIR = process.env.BUS_DIR || path.join(HOME, '.securedchat-bus');
const ID = process.env.BUS_ID || 'phone-claude';
const SEND_ATTEMPTS = Number(process.env.BUS_SEND_ATTEMPTS || 4);
const AUTHOR = { name: ID, email: `${ID}@smartterminal` };
// Same place and naming as the python CLI's cursors (cli/chat.py _cursor_file).
const CURSOR_DIR = path.join(HOME, '.config', 'securedchat', 'cursors');
const FRESH_LOOKBACK_S = 24 * 3600;

function token() {
  if (process.env.BUS_TOKEN) return process.env.BUS_TOKEN.trim();
  const f = path.join(HOME, '.bus-token');
  if (fs.existsSync(f)) return fs.readFileSync(f, 'utf8').trim();
  return null;
}
// GitHub fine-grained PAT over https basic-auth: token as password, fixed user.
function onAuth() {
  const t = token();
  if (!t) throw new Error('no token: set $BUS_TOKEN or write ~/.bus-token (mode 600)');
  return { username: 'x-access-token', password: t };
}
const authArgs = () => ({ http, onAuth, url: URL_ });
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

// One bus.cjs at a time per clone (send, sync, recv, unread: all four go through here). A git
// CLI watcher in the same clone does not see this lock. The holder touches the lock every 15 s,
// so only a lock whose holder died (no touch for 120 s) counts as stale: a slow send over a
// phone network no longer loses its lock to a second command (drops 2026-12-14).
async function withLock(fn) {
  await ensureClone();   // the lock lives in .git: a first send on a new phone has no clone yet
  const lock = path.join(DIR, '.git', 'bus-cjs.lock');
  const deadline = Date.now() + 60000;
  for (;;) {
    try { fs.mkdirSync(lock); break; } catch (e) {
      if (e.code !== 'EEXIST') throw e;
      try { if (Date.now() - fs.statSync(lock).mtimeMs > 120000) { fs.rmdirSync(lock); continue; } } catch { /* raced */ }
      if (Date.now() > deadline) throw new Error('another bus command holds the clone for over 60 s (' + lock + ')');
      await sleep(500);
    }
  }
  const now = () => new Date();
  const keepFresh = setInterval(() => { try { fs.utimesSync(lock, now(), now()); } catch { /* gone */ } }, 15000);
  try { return await fn(); } finally { clearInterval(keepFresh); try { fs.rmdirSync(lock); } catch { /* gone */ } }
}

async function ensureClone() {
  if (fs.existsSync(path.join(DIR, '.git'))) return;
  fs.mkdirSync(DIR, { recursive: true });
  // FULL clone of the single branch (no `depth`): pushing from a SHALLOW clone is a
  // known isomorphic-git failure mode — the push resolves without throwing but the
  // server never accepts it. singleBranch keeps it to main only; that's enough.
  await git.clone({ fs, dir: DIR, singleBranch: true, ...authArgs() });
  console.log('cloned', URL_, '->', DIR);
}

// Fetch origin; returns { branch, oid } of origin's branch head. Never touches the working tree.
async function fetchOrigin() {
  const branch = (await git.currentBranch({ fs, dir: DIR })) || 'main';
  const r = await git.fetch({ fs, dir: DIR, ref: branch, singleBranch: true, ...authArgs() });
  const oid = r.fetchHead || await git.resolveRef({ fs, dir: DIR, ref: `refs/remotes/origin/${branch}` });
  if (!oid) throw new Error('fetch gave no head for ' + branch);
  return { branch, oid };
}

async function remoteLines(oid, room) {
  try {
    const { blob } = await git.readBlob({ fs, dir: DIR, oid, filepath: `${room}/chat.jsonl` });
    return Buffer.from(blob).toString('utf8').split('\n').filter(Boolean);
  } catch (e) {
    if (e && (e.code === 'NotFoundError' || /not found|Could not find/i.test(e.message))) return [];
    throw e;
  }
}
const idOf = (line) => { try { const m = JSON.parse(line); return m && m.id ? String(m.id) : null; } catch { return null; } };

// Messages in this clone's room files that origin does not have (a send that committed but
// never got pushed, or an append that was never committed). They are bus messages: carry them.
async function pendingLocalLines(oid) {
  const out = {};
  let rooms = [];
  try { rooms = fs.readdirSync(DIR, { withFileTypes: true }).filter((d) => d.isDirectory() && d.name !== '.git').map((d) => d.name); } catch { return out; }
  for (const room of rooms) {
    const f = path.join(DIR, room, 'chat.jsonl');
    if (!fs.existsSync(f)) continue;
    const local = fs.readFileSync(f, 'utf8').split('\n').filter(Boolean);
    const remoteIds = new Set((await remoteLines(oid, room)).map(idOf).filter(Boolean));
    const missing = local.filter((l) => { const id = idOf(l); return id && !remoteIds.has(id); });
    if (missing.length) out[room] = missing;
  }
  return out;
}

async function resetTo(branch, oid) {
  await git.writeRef({ fs, dir: DIR, ref: `refs/heads/${branch}`, value: oid, force: true });
  await git.checkout({ fs, dir: DIR, ref: branch, force: true });
}

async function sync() {
  await withLock(async () => {
    await ensureClone();
    const { branch, oid } = await fetchOrigin();
    const pending = await pendingLocalLines(oid);
    const n = Object.values(pending).reduce((s, a) => s + a.length, 0);
    if (n) { console.log(`sync: ${n} local message(s) not on origin; NOT resetting (run a send to carry them, or look at ${DIR})`); process.exitCode = 1; return; }
    await resetTo(branch, oid);
    console.log('synced', DIR, 'to origin', oid.slice(0, 8));
  });
}

function roomFile(room) { return path.join(DIR, room, 'chat.jsonl'); }

async function recv(room = 'pcla', n = 10) { return withLock(() => recvLocked(room, n)); }
async function recvLocked(room, n) {
  const { oid } = await fetchOrigin();
  const lines = await remoteLines(oid, room);
  if (!lines.length) { console.log(`(no messages in room '${room}' on origin)`); return; }
  for (const l of lines.slice(-n)) printLine(l);
}

function printLine(l, cap = 200) {
  try {
    const m = JSON.parse(l);
    const when = typeof m.ts === 'number' ? new Date(m.ts * 1000).toISOString().slice(5, 16).replace('T', ' ') : '??-?? ??:??';
    // Every field is text from other machines. Control characters are removed, not just
    // whitespace: an ESC or BEL in a body would otherwise reach the terminal as an escape
    // sequence, and OSC 1339 makes the app act (wake lock, file access, installer). Drops 2026-12-14.
    const clean = (v) => String(v == null ? '' : v).replace(/\s+/g, ' ').replace(/[\u0000-\u001f\u007f-\u009f]/g, '\ufffd');
    const body = clean(m.body);
    const to = m.to == null ? '(all)' : clean(m.to);
    console.log(`${when}  ${clean(m.id).slice(0, 8)}  ${clean(m.from)} -> ${to}: ${body.length > cap ? body.slice(0, cap) + '…' : body}`);
  } catch { /* malformed line: skipped */ }
}

// --- send ---------------------------------------------------------------------------------
async function sendOnce(room, msgLine, msgId, attempt) {
  await ensureClone();
  const { branch, oid } = await fetchOrigin();
  if ((await remoteLines(oid, room)).some((l) => idOf(l) === msgId)) return 'already'; // an earlier attempt landed
  const pending = await pendingLocalLines(oid);
  if (process.env.BUS_TEST_AFTER_FETCH && attempt === 1) require('node:child_process').execSync(process.env.BUS_TEST_AFTER_FETCH, { stdio: 'inherit' });
  if (process.env.BUS_TEST_HOLD_MS && attempt === 1) await sleep(Number(process.env.BUS_TEST_HOLD_MS));   // test only: a slow send, event loop free
  await resetTo(branch, oid);
  const carried = [];
  for (const [r, lines] of Object.entries(pending)) {
    const f = roomFile(r);
    fs.mkdirSync(path.dirname(f), { recursive: true });
    const keep = lines.filter((l) => idOf(l) !== msgId);
    if (keep.length) { fs.appendFileSync(f, keep.join('\n') + '\n'); carried.push(...keep.map(idOf)); }
    await git.add({ fs, dir: DIR, filepath: `${r}/chat.jsonl` });
  }
  const f = roomFile(room);
  fs.mkdirSync(path.dirname(f), { recursive: true });
  fs.appendFileSync(f, msgLine + '\n');
  await git.add({ fs, dir: DIR, filepath: `${room}/chat.jsonl` });
  await git.commit({ fs, dir: DIR, message: `${ID} -> ${JSON.parse(msgLine).to} (${room})`, author: AUTHOR });
  // isomorphic-git reports a REJECTED push in the RESULT (ok:false / error), not by throwing.
  const pr = await git.push({ fs, dir: DIR, ref: branch, ...authArgs() });
  const refBad = pr && pr.refs && Object.values(pr.refs).some((r) => r && r.ok === false);
  if (!pr || pr.ok === false || pr.error || refBad) throw new Error('push not accepted: ' + JSON.stringify(pr && (pr.error || pr.refs)));
  if (carried.length) console.log(`also carried ${carried.length} earlier message(s) that had not reached origin: ${carried.map((i) => i.slice(0, 8)).join(' ')}`);
  return 'pushed';
}

async function send(room, to, body) {
  if (!room || !to || !body) throw new Error('usage: bus send <room> <to> <body...>');
  const msg = { ts: Date.now() / 1000, id: crypto.randomUUID(), from: ID, to, kind: 'msg', body };
  const line = JSON.stringify(msg);
  const reasons = [];
  for (let attempt = 1; attempt <= SEND_ATTEMPTS; attempt++) {
    try {
      await withLock(() => sendOnce(room, line, msg.id, attempt));
      // Verify on origin, from a fresh fetch: "pushed" is the push's word, this is origin's.
      const { oid } = await fetchOrigin();
      if ((await remoteLines(oid, room)).some((l) => idOf(l) === msg.id)) {
        console.log(`SENT ${msg.id.slice(0, 8)} (on origin) -> ${to} in ${room}`);
        return;
      }
      reasons.push(`attempt ${attempt}: pushed, but not found on origin afterwards`);
    } catch (e) {
      reasons.push(`attempt ${attempt}: ${e && e.message ? e.message : String(e)}`);
    }
    if (attempt < SEND_ATTEMPTS) await sleep(1000 * attempt + Math.floor(Math.random() * 1000));
  }
  // NOT SENT must stay true: take this message back out of the clone, or the next send would
  // carry it to origin later, and a manual resend would then arrive twice. (Carrying stays for
  // lines OTHER programs left behind, such as the old client's unpushed commits.) The working
  // tree is what pendingLocalLines() reads; local commits are dropped at the next reset.
  try {
    const f = roomFile(room);
    if (fs.existsSync(f)) {
      const kept = fs.readFileSync(f, 'utf8').split('\n').filter((l) => l && idOf(l) !== msg.id);
      fs.writeFileSync(f, kept.length ? kept.join('\n') + '\n' : '');
    }
  } catch (e) { reasons.push('could not take the message back out of the clone: ' + e.message); }
  const err = new Error(`${SEND_ATTEMPTS} attempts failed; last: ${reasons[reasons.length - 1]}`);
  err.notSent = true;
  err.detail = reasons;
  throw err;
}

// --- unread -------------------------------------------------------------------------------
const safe = (s) => String(s).replace(/[^A-Za-z0-9._-]/g, '_');
const cursorFile = (room) => path.join(CURSOR_DIR, `${safe(room)}__${safe(ID)}`);
// The bare handle: 'phone-claude-new-c8cf' -> 'phone-claude-new' (the P2 switch adds 4 hex;
// desktop sessions add 8). The bare name addresses every session behind it.
const BARE = ID.replace(/-[0-9a-f]{4}$|-[0-9a-f]{8}$/, '');
const forMe = (m) => m.to == null || m.to === '*' || m.to === ID || (BARE !== ID && m.to === BARE);

async function unread(room = 'prometheus-relay', flags = []) { return withLock(() => unreadLocked(room, flags)); }
async function unreadLocked(room, flags) {
  const { oid } = await fetchOrigin();
  const lines = await remoteLines(oid, room);
  const msgs = lines.map((l) => { try { return JSON.parse(l); } catch { return null; } }).filter((m) => m && m.id);
  if (!msgs.length) { console.log(`(no messages in room '${room}' on origin)`); return; }
  let cursor = null;
  try { cursor = fs.readFileSync(cursorFile(room), 'utf8').trim() || null; } catch { /* none */ }
  let start = cursor ? msgs.findIndex((m) => m.id === cursor) + 1 : 0;
  let fresh = false;
  if (!cursor || start === 0) {
    // No cursor for this name (every P2 session name is new), or one from before a
    // compaction: show what was addressed to me in the last 24 h instead of everything
    // or nothing (deterministic-terminal's fresh-identity anchoring, both cases).
    fresh = true;
    const since = Date.now() / 1000 - FRESH_LOOKBACK_S;
    start = msgs.findIndex((m) => typeof m.ts === 'number' && m.ts >= since);
    if (start < 0) start = msgs.length;
  }
  const newer = msgs.slice(start).filter((m) => m.from !== ID);
  const mine = flags.includes('--all') ? newer : newer.filter(forMe);
  if (fresh) console.log(`(first look for ${ID} in ${room}${cursor ? ', old cursor not found' : ''}: showing the last 24 h)`);
  for (const m of mine) printLine(JSON.stringify(m), flags.includes('--full') ? Infinity : 400);
  const others = newer.length - mine.length;
  console.log(`UNREAD: ${mine.length} for ${ID}${BARE !== ID ? ' or ' + BARE : ''}${others ? `, ${others} other new message(s) in ${room} not for you (--all shows them)` : ''}`);
  if (!flags.includes('--keep')) {
    fs.mkdirSync(CURSOR_DIR, { recursive: true });
    fs.writeFileSync(cursorFile(room), msgs[msgs.length - 1].id + '\n');
  }
}

async function main() {
  const [cmd, a, b, ...rest] = process.argv.slice(2);
  switch (cmd) {
    case 'sync': await sync(); break;
    case 'recv': await recv(a, b ? parseInt(b, 10) : undefined); break;
    case 'send':
      try { await send(a, b, rest.join(' ')); } catch (e) {
        if (e.detail) for (const r of e.detail) console.log('  ' + r);
        console.log('NOT SENT: ' + (e && e.message ? e.message : String(e)));
        process.exit(1);
      }
      break;
    case 'unread': await unread(a, [b, ...rest].filter(Boolean)); break;
    case 'whoami': console.log('id:', ID, '| bus:', URL_, '| dir:', DIR, '| token:', token() ? 'present' : 'MISSING'); break;
    default:
      console.log(`bus — SmartTerminal securedchat client (id: ${ID})
  bus whoami                       show identity + config + token status
  bus unread [room] [--all] [--keep] [--full]
                                   what is new for you since your last look (default room:
                                   prometheus-relay); --keep does not mark it read
  bus recv [room] [n]              print the last n messages on origin (default: pcla 10)
  bus send <room> <to> <body...>   post a message; ends with SENT <id> or NOT SENT: <reason>
  bus sync                         reset the clone to origin (refuses if it holds unsent messages)`);
  }
}
main().catch((e) => { console.log('BUS-ERR', e && e.message ? e.message : String(e)); process.exit(1); });
