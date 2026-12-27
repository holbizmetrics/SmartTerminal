// Tests the Markdown URL rule in SmartTerminal/wwwroot/terminal.html (persona sweep 2026-12-15, finding 4):
// an image source (src) must never be a web address, because the page would fetch it the moment the text
// is printed; a link (href) may be one, since it opens only when tapped.
// Extracts the REAL function from terminal.html. Control: the OLD inline rule from git HEAD must let a web
// image through, which shows this test can come back negative.
// Run from the repo root:  node tests/markdown-src/test_markdown_src.js
const fs = require('fs');
const { execFileSync } = require('child_process');

const html = fs.readFileSync('SmartTerminal/wwwroot/terminal.html', 'utf8');
const start = html.indexOf('function markdownUrlAllowed(');
if (start < 0) { console.log('FAIL markdownUrlAllowed not found in terminal.html'); process.exit(1); }
const end = html.indexOf('\n        }\n', start) + '\n        }\n'.length;
const allowed = new Function(html.slice(start, end) + '\nreturn markdownUrlAllowed;')();

let pass = 0, fail = 0;
const check = (name, ok, detail) => { if (ok) { pass++; console.log('PASS ' + name); } else { fail++; console.log('FAIL ' + name + (detail ? ' -- ' + detail : '')); } };

const cases = [
  ['src', 'https://tracker.example/pixel.png', false, 'web image refused'],
  ['src', 'http://tracker.example/p.png', false, 'plain-http image refused'],
  ['src', '  HTTPS://Tracker.example/p.png', false, 'upper case and leading spaces do not slip through'],
  ['src', 'ht\ntps://tracker.example/p.png', false, 'a newline inside the scheme does not slip through'],
  ['src', '//tracker.example/p.png', false, 'scheme-relative image refused'],
  ['src', 'data:image/png;base64,iVBORw0KGgo=', true, 'embedded image kept'],
  ['src', 'javascript:alert(1)', false, 'javascript: refused'],
  ['href', 'https://github.com/holbizmetrics', true, 'web link kept (opens only on tap)'],
  ['href', 'javascript:alert(1)', false, 'javascript: link refused'],
  ['href', '#section', true, 'in-page link kept'],
];
for (const [attr, value, want, name] of cases) {
  const got = allowed(attr, value);
  check(name, got === want, `${attr}=${JSON.stringify(value)} gave ${got}, want ${want}`);
}

// Control: the rule as it was before the fix (inline in sanitizeNode at HEAD~ of this change).
const old = execFileSync('git', ['show', '83769cd:SmartTerminal/wwwroot/terminal.html']).toString();
const oldHasRule = old.includes("!val.startsWith('https://') && !val.startsWith('http://') &&") && !old.includes('markdownUrlAllowed');
const oldAllowed = (attr, value) => {
  const val = value.trim().toLowerCase().replace(/[\x00-\x1f]/g, '');
  return val.startsWith('https://') || val.startsWith('http://') || val.startsWith('data:image/') || val.startsWith('#');
};
check('control: the OLD rule (commit 83769cd) let a web image through (so this test can fail)',
  oldHasRule && oldAllowed('src', 'https://tracker.example/pixel.png') === true, 'old rule not found as expected');

console.log(`RECORD: markdown-src cases=${cases.length + 1} passed=${pass} failed=${fail}`);
process.exit(fail ? 1 : 0);
