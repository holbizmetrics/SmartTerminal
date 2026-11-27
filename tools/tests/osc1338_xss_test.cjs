#!/usr/bin/env node
// osc1338_xss_test.cjs -- hostile terminal output must never run script in the terminal page (PCLA courier row 517).
//
// Runs the REAL render code: the functions are cut out of SmartTerminal/wwwroot/terminal.html by name on every run
// (plus the "BEGIN/END untrusted-markup" block when present), so this test cannot drift from the shipped page.
// Only the xterm surface is stubbed (term.registerMarker / registerDecoration attach the overlay to the live page).
// The vendored marked + mermaid are loaded, and mermaid is initialised with the page's own config (securityLevel strict).
//
//   node tools/tests/osc1338_xss_test.cjs [path/to/terminal.html]   ->  RECORD: osc1338-xss passed=N failed=M
//
// Each ATTACK case must record ZERO hits. Each POSITIVE case must still render. The HARNESS CONTROL must record a hit
// (it proves this harness can see script execution at all -- without it, "no hits" would mean nothing).
const fs = require("fs");
const path = require("path");
const { chromium } = require("playwright");

const ROOT = path.resolve(__dirname, "..", "..");
const PAGE_FILE = process.argv[2] || path.join(ROOT, "SmartTerminal", "wwwroot", "terminal.html");
const VENDOR = path.join(ROOT, "SmartTerminal", "wwwroot", "vendor");
const html = fs.readFileSync(PAGE_FILE, "utf8");

function cutFunction(name) {
  const at = html.indexOf("function " + name + "(");
  if (at < 0) return "";
  const open = html.indexOf("{", at);
  let depth = 0;
  for (let i = open; i < html.length; i++) {
    if (html[i] === "{") depth++;
    else if (html[i] === "}" && --depth === 0) return html.slice(at, i + 1);
  }
  throw new Error("unbalanced braces in function " + name);
}
const block = (() => {
  const a = html.indexOf("// BEGIN untrusted-markup"), b = html.indexOf("// END untrusted-markup");
  return a >= 0 && b > a ? html.slice(a, b) : "";
})();
const NAMES = ["sanitizeSvgElement", "createMediaOverlay", "attachMediaOverlay", "renderMermaidAtCursor",
               "renderSvgAtCursor", "renderMarkdownAtCursor"];
const code = [block, ...NAMES.map(cutFunction)].join("\n");
const mermaidInit = (() => {
  const a = html.indexOf("mermaid.initialize({"); const b = html.indexOf("});", a);
  return a >= 0 && b > a ? html.slice(a, b + 3) : "mermaid.initialize({ startOnLoad: false, securityLevel: 'strict' });";
})();

const STUBS = `
window.hits = [];
var richOverlays = new Map(); var mermaidCounter = 0; var __mid = 0;
var term = { options: { theme: { red: '#e94560' } },
  registerMarker: function () { return { id: ++__mid }; },
  registerDecoration: function () { var host = document.createElement('div'); host.className = 'deco';
    document.body.appendChild(host); return { onRender: function (cb) { cb(host); }, onDispose: function () {} }; } };
`;

const ATTACKS = {
  "SVG: <img onerror> beside the svg, zero-click (Codex probe B)": ["svg", `<img src="x:" onerror="hits.push('svg-img')"><svg><rect/></svg>`],
  "SVG: root <svg onclick>, clicked (Codex finding 1)": ["svg", `<svg id="atk-root" onclick="hits.push('root-click')" width="60" height="60"><rect width="60" height="60"/></svg>`, "#atk-root"],
  "SVG: root <svg onload>": ["svg", `<svg onload="hits.push('root-load')"><rect/></svg>`],
  "SVG: child <image onerror>": ["svg", `<svg><image href="x:" onerror="hits.push('child-img')"/></svg>`],
  "SVG: <foreignObject><img onerror>": ["svg", `<svg><foreignObject width="10" height="10"><img src="x:" onerror="hits.push('fo-img')"/></foreignObject></svg>`],
  "SVG: <a href=\"jav&#x09;ascript:\"> (tab-obfuscated), clicked": ["svg", `<svg width="80" height="40"><a id="atk-tab" href="jav&#x09;ascript:hits.push('tab-js')"><rect width="80" height="40"/></a></svg>`, "#atk-tab"],
  "SVG: <animate> rewriting href to javascript:, clicked": ["svg", `<svg width="80" height="40"><a id="atk-anim"><animate attributeName="href" to="javascript:hits.push('anim')" begin="0s" fill="freeze"/><rect width="80" height="40"/></a></svg>`, "#atk-anim"],
  "SVG: <script> inside the svg": ["svg", `<svg><script>hits.push('svg-script')</script><rect/></svg>`],
  "Markdown: raw <img onerror>, zero-click (OSC 1337 sibling)": ["md", `# hi\n\n<img src="x:" onerror="hits.push('md-img')">`],
  "Markdown: <details open ontoggle>": ["md", `<details open ontoggle="hits.push('md-toggle')"><summary>s</summary>x</details>`],
};

(async () => {
  let P = 0, F = 0;
  const check = (name, ok, got) => { if (ok) { P++; console.log("  PASS " + name); } else { F++; console.log("  FAIL " + name + "  (" + JSON.stringify(got).slice(0, 240) + ")"); } };
  const browser = await chromium.launch();
  const page = await browser.newPage();
  page.on("pageerror", e => console.log("  [pageerror] " + e.message));
  await page.setContent("<!doctype html><html><body></body></html>");
  await page.addScriptTag({ path: path.join(VENDOR, "marked", "marked.min.js") });
  await page.addScriptTag({ path: path.join(VENDOR, "mermaid", "mermaid.min.js") });
  await page.addScriptTag({ content: STUBS + "\n" + code + "\n;try{" + mermaidInit + "}catch(e){console.warn(e)}" });

  const run = async (kind, payload, clickSel) => {
    await page.evaluate(() => { window.hits = []; document.querySelectorAll('.deco').forEach(d => d.remove()); });
    await page.evaluate(([k, p]) => { if (k === "svg") renderSvgAtCursor(p); else if (k === "md") renderMarkdownAtCursor(p, false); else renderMermaidAtCursor(p); }, [kind, payload]);
    await page.waitForTimeout(600);
    if (clickSel) await page.click(clickSel, { timeout: 1500, force: true }).catch(() => {});
    await page.waitForTimeout(300);
    return page.evaluate(() => window.hits.slice());
  };

  // HARNESS CONTROL: the unsafe pattern itself (innerHTML into a detached div of the live page) must be seen executing.
  await page.evaluate(() => { window.hits = []; const t = document.createElement('div'); t.innerHTML = `<img src="x:" onerror="hits.push('control')">`; });
  await page.waitForTimeout(600);
  const ctl = await page.evaluate(() => window.hits.slice());
  check("HARNESS CONTROL: raw innerHTML of <img onerror> IS seen executing here", ctl.includes("control"), ctl);

  for (const [name, [kind, payload, click]] of Object.entries(ATTACKS)) {
    const hits = await run(kind, payload, click);
    check("ATTACK blocked -- " + name, hits.length === 0, hits);
  }

  // POSITIVE controls: real content must still render
  const sample = fs.readFileSync(path.join(ROOT, "tools", "tests", "fixtures", "sample.svg"), "utf8");
  await run("svg", sample);
  const svgOk = await page.evaluate(() => { const s = document.querySelector('.deco svg'); return s ? { circles: s.querySelectorAll('circle').length, fill: (s.querySelector('rect') || {}).getAttribute && s.querySelector('rect').getAttribute('fill'), vb: s.getAttribute('viewBox') } : null; });
  check("POSITIVE: the repo's sample.svg renders with its shapes and attributes", svgOk && svgOk.circles >= 2 && svgOk.fill && svgOk.vb, svgOk);
  await run("mermaid", "graph TD;\n  A[StartLabel] --> B[EndLabel]");
  await page.waitForTimeout(1500);
  const mm = await page.evaluate(() => { const d = [...document.querySelectorAll('.deco')].pop(); return d ? { svg: !!d.querySelector('svg'), text: d.textContent } : null; });
  check("POSITIVE: a real mermaid flowchart renders, labels included (StartLabel, EndLabel)",
        mm && mm.svg && /StartLabel/.test(mm.text) && /EndLabel/.test(mm.text), mm);
  await run("md", "# Title\n\nSome **bold** text and a [link](https://example.com/page).\n\n![pic](https://example.com/x.png)");
  const md = await page.evaluate(() => { const d = [...document.querySelectorAll('.deco')].pop(); return d ? { h1: (d.querySelector('h1') || {}).textContent, strong: !!d.querySelector('strong'), href: (d.querySelector('a') || { getAttribute: () => null }).getAttribute('href'), img: (d.querySelector('img') || { getAttribute: () => null }).getAttribute('src') } : null; });
  check("POSITIVE: ordinary markdown renders (heading, bold, https link kept)", md && md.h1 === "Title" && md.strong && md.href === "https://example.com/page", md);
  check("POSITIVE: a markdown image keeps its https src", md && md.img === "https://example.com/x.png", md);

  await browser.close();
  console.log(`\nRECORD: osc1338-xss passed=${P} failed=${F}   (page: ${path.relative(ROOT, PAGE_FILE)}, untrusted-markup block: ${block ? "present" : "absent"})`);
  process.exit(F ? 1 : 0);
})().catch(e => { console.error(e); process.exit(2); });
