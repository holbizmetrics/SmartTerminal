#!/usr/bin/env node
// osc_utf8_test.cjs -- non-ASCII text sent as base64 must arrive intact on every decode path (PCLA courier row 518).
//
// Runs the REAL code: handleOsc1338, handleOsc1337 and termWrite/termPaste are cut out of
// SmartTerminal/wwwroot/terminal.html by name on every run, plus the renderers they call and the
// "BEGIN/END untrusted-markup" block. On an older page where the OSC 1337 handler is still an
// anonymous function inside registerOscHandler(1337, ...), that function is cut out instead, so the
// same test runs on the old and the new page. Only xterm is stubbed.
//
//   node tools/tests/osc_utf8_test.cjs [path/to/terminal.html]   ->  RECORD: osc-utf8 passed=N failed=M
//
// The senders encode UTF-8 bytes (C# Encoding.UTF8.GetBytes; tools/tcat, phone-home/tcat.js Buffer.toString('base64')),
// so every case below encodes the same way: Buffer.from(text, 'utf8').toString('base64').
const fs = require("fs");
const path = require("path");
const { chromium } = require("playwright");

const ROOT = path.resolve(__dirname, "..", "..");
const PAGE_FILE = process.argv[2] || path.join(ROOT, "SmartTerminal", "wwwroot", "terminal.html");
const VENDOR = path.join(ROOT, "SmartTerminal", "wwwroot", "vendor");
const html = fs.readFileSync(PAGE_FILE, "utf8");

function braceSlice(from) {
  const open = html.indexOf("{", from);
  let depth = 0;
  for (let i = open; i < html.length; i++) {
    if (html[i] === "{") depth++;
    else if (html[i] === "}" && --depth === 0) return html.slice(from, i + 1);
  }
  throw new Error("unbalanced braces at " + from);
}
const cutFunction = name => { const at = html.indexOf("function " + name + "("); return at < 0 ? "" : braceSlice(at); };
const block = (() => { const a = html.indexOf("// BEGIN untrusted-markup"), b = html.indexOf("// END untrusted-markup");
  return a >= 0 && b > a ? html.slice(a, b) : ""; })();
const osc1337 = (() => {
  const named = cutFunction("handleOsc1337");
  if (named) return { src: named, how: "named" };
  const at = html.indexOf("function(data)", html.indexOf("registerOscHandler(1337"));
  return { src: "var handleOsc1337 = " + braceSlice(at) + ";", how: "anonymous, cut from registerOscHandler(1337)" };
})();
const NAMES = ["decodeBase64Utf8", "termWrite", "termPaste", "handleOsc1338", "sanitizeSvgElement", "createMediaOverlay",
               "attachMediaOverlay", "renderMermaidAtCursor", "renderSvgAtCursor", "renderMarkdownAtCursor", "renderLatexAtCursor"];
const code = [block, ...NAMES.map(cutFunction), osc1337.src].join("\n");
const mermaidInit = (() => { const a = html.indexOf("mermaid.initialize({"); const b = html.indexOf("});", a);
  return a >= 0 && b > a ? html.slice(a, b + 3) : "mermaid.initialize({ startOnLoad: false, securityLevel: 'strict' });"; })();

const STUBS = `
window.written = []; window.pasted = [];
var richOverlays = new Map(); var mermaidCounter = 0; var __mid = 0;
var OSC1338_LIMITS = { mermaid: 65536, svg: 262144, audio: 4194304, image: 2097152 };
var term = { options: { theme: { red: '#e94560' } }, buffer: { active: { cursorX: 0 } },
  write: function (t) { written.push(t); }, paste: function (t) { pasted.push(t); },
  registerMarker: function () { return { id: ++__mid }; },
  registerDecoration: function () { var host = document.createElement('div'); host.className = 'deco';
    document.body.appendChild(host); return { onRender: function (cb) { cb(host); }, onDispose: function () {} }; } };
`;

const TEXT = "Grüße → café — ✓ 日本語 🚀";   // the row's own example, plus a 3-byte arrow/dash, CJK and a 4-byte emoji
const b64 = s => Buffer.from(s, "utf8").toString("base64");

(async () => {
  let P = 0, F = 0;
  const check = (name, ok, got) => { if (ok) { P++; console.log("  PASS " + name); } else { F++; console.log("  FAIL " + name + "  (got " + JSON.stringify(got).slice(0, 200) + ")"); } };
  const browser = await chromium.launch();
  const page = await browser.newPage();
  page.on("pageerror", e => console.log("  [pageerror] " + e.message));
  await page.setContent("<!doctype html><html><head><meta charset='utf-8'></head><body></body></html>");
  for (const f of [["marked", "marked.min.js"], ["mermaid", "mermaid.min.js"], ["katex", "katex.min.js"]])
    await page.addScriptTag({ path: path.join(VENDOR, ...f) });
  await page.addScriptTag({ content: STUBS + "\n" + code + "\n;try{" + mermaidInit + "}catch(e){console.warn(e)}" });

  const lastDeco = () => page.evaluate(() => { const d = [...document.querySelectorAll('.deco')].pop();
    return d ? { text: d.textContent, title: (d.querySelector('[title]') || {}).title || null } : null; });
  const reset = () => page.evaluate(() => { written = []; pasted = []; document.querySelectorAll('.deco').forEach(d => d.remove()); });

  // HARNESS CONTROL: this harness can tell mangled from intact -- bare atob() of the same base64 must NOT equal TEXT.
  const raw = await page.evaluate(s => atob(s), b64(TEXT));
  check("HARNESS CONTROL: bare atob() of the UTF-8 base64 is mangled here (" + JSON.stringify(raw.slice(0, 8)) + ")", raw !== TEXT, raw);

  // OSC 1338 type=svg: the text inside a <text> element
  await reset();
  await page.evaluate(d => handleOsc1338("type=svg;data=" + d), b64(`<svg width="300" height="30"><text x="0" y="20">${TEXT}</text></svg>`));
  await page.waitForTimeout(300);
  let d = await lastDeco();
  check("OSC 1338 svg: <text> shows the exact text", d && d.text.includes(TEXT), d && d.text);

  // OSC 1338 type=mermaid: a node label
  await reset();
  await page.evaluate(d => handleOsc1338("type=mermaid;data=" + d), b64(`graph TD;\n  A["${TEXT}"] --> B[End]`));
  await page.waitForTimeout(1800);
  d = await lastDeco();
  check("OSC 1338 mermaid: the node label shows the exact text", d && d.text.includes(TEXT), d && d.text);

  // OSC 1337 markdown
  await reset();
  await page.evaluate(d => handleOsc1337("markdown=" + d), b64(`# ${TEXT}\n\nbody ${TEXT}`));
  await page.waitForTimeout(300);
  d = await lastDeco();
  check("OSC 1337 markdown: heading and body show the exact text", d && d.text.split(TEXT).length === 3, d && d.text);

  // OSC 1337 latex: the overlay keeps its source (title / data attribute) -- compare that, KaTeX re-typesets the glyphs
  await reset();
  const LATEX = "\\text{Grüße} \\to x";
  await page.evaluate(d => handleOsc1337("latex=" + d + ";mode=inline"), b64(LATEX));
  await page.waitForTimeout(300);
  d = await lastDeco();
  check("OSC 1337 latex: the overlay's source is the exact text", d && d.title === LATEX, d);

  // termWrite / termPaste (already decoded correctly before row 518 -- these are regression checks)
  await reset();
  await page.evaluate(d => { termWrite(d); termPaste(d); }, b64(TEXT));
  const wp = await page.evaluate(() => ({ w: written.slice(), p: pasted.slice() }));
  check("termWrite: shell output arrives exact", wp.w.length === 1 && wp.w[0] === TEXT, wp.w);
  check("termPaste: pasted text arrives exact", wp.p.length === 1 && wp.p[0] === TEXT, wp.p);

  // ASCII is unchanged on every path (the fix must not alter the common case)
  await reset();
  await page.evaluate(d => termWrite(d), b64("plain ascii $ ls -la\r\n"));
  const asc = await page.evaluate(() => written.slice());
  check("termWrite: ASCII unchanged", asc[0] === "plain ascii $ ls -la\r\n", asc);

  await browser.close();
  console.log(`\nRECORD: osc-utf8 passed=${P} failed=${F}   (page: ${path.relative(ROOT, PAGE_FILE)}; OSC 1337 handler: ${osc1337.how})`);
  process.exit(F ? 1 : 0);
})().catch(e => { console.error(e); process.exit(2); });
