// Checks termRowsToText() from wwwroot/terminal.html against a fake xterm buffer.
// Run: node tests/copy-wrap/test_copy_wrap.js   (from the repo root)
// It extracts the REAL function from terminal.html, so it tests what ships.
// The control re-runs the OLD per-row loop on the same buffer and must FAIL the
// wrapped-URL case, which proves the test can come back negative.
const fs = require("fs");
const path = require("path");

const html = fs.readFileSync(path.join(__dirname, "..", "..", "SmartTerminal", "wwwroot", "terminal.html"), "utf8");
const start = html.indexOf("function termRowsToText(");
if (start < 0) { console.log("FAIL termRowsToText not found in terminal.html"); process.exit(1); }
let depth = 0, end = -1;
for (let i = html.indexOf("{", start); i < html.length; i++) {
    if (html[i] === "{") depth++;
    if (html[i] === "}") { depth--; if (depth === 0) { end = i + 1; break; } }
}
const termRowsToText = new Function(html.slice(start, end) + "\nreturn termRowsToText;")();

// Fake buffer: each row = { text (exactly as the screen shows it, width-padded), isWrapped }.
function makeBuf(cols, rows) {
    return {
        length: rows.length,
        getLine(i) {
            const r = rows[i];
            if (!r) return undefined;
            const padded = r.text.padEnd(cols, " ");
            return { isWrapped: !!r.isWrapped, translateToString(trim) { return trim ? padded.replace(/\s+$/, "") : padded; } };
        }
    };
}
function oldLoop(buf, s, e) {   // the code before 2026-12-12
    const lines = [];
    for (let i = s; i < e && i < buf.length; i++) { const l = buf.getLine(i); lines.push(l ? l.translateToString(true) : ""); }
    while (lines.length && lines[lines.length - 1] === "") lines.pop();
    return lines.join("\n");
}

const cases = [
    { name: "wrapped URL joins", cols: 16, rows: [{ text: "https://example." }, { text: "org/page", isWrapped: true }],
      want: "https://example.org/page" },
    { name: "space at the wrap point survives", cols: 10, rows: [{ text: "hello wor " }, { text: "ld again", isWrapped: true }],
      want: "hello wor ld again" },
    { name: "real line breaks stay", cols: 10, rows: [{ text: "line one" }, { text: "line two" }],
      want: "line one\nline two" },
    { name: "three-row wrap", cols: 4, rows: [{ text: "abcd" }, { text: "efgh", isWrapped: true }, { text: "ij", isWrapped: true }, { text: "next" }],
      want: "abcdefghij\nnext" },
    { name: "screen starting mid-wrap keeps its first row", cols: 4, rows: [{ text: "abcd" }, { text: "efgh", isWrapped: true }, { text: "ij", isWrapped: true }],
      start: 1, want: "efghij" },
    { name: "trailing empty rows dropped", cols: 6, rows: [{ text: "x" }, { text: "" }, { text: "" }],
      want: "x" },
];

let pass = 0, fail = 0;
for (const c of cases) {
    const buf = makeBuf(c.cols, c.rows);
    const got = termRowsToText(buf, c.start || 0, buf.length);
    if (got === c.want) { pass++; console.log("PASS " + c.name); }
    else { fail++; console.log("FAIL " + c.name + "\n   want " + JSON.stringify(c.want) + "\n   got  " + JSON.stringify(got)); }
}
// Control: the old code must get the wrapped URL WRONG on this same fake buffer.
const ctrlBuf = makeBuf(16, cases[0].rows);
const ctrl = oldLoop(ctrlBuf, 0, ctrlBuf.length);
const controlOk = ctrl !== cases[0].want;
console.log((controlOk ? "PASS" : "FAIL") + " control: old per-row code splits the URL (got " + JSON.stringify(ctrl) + ")");
if (controlOk) pass++; else fail++;
console.log("RECORD: copy-wrap cases=" + (cases.length + 1) + " passed=" + pass + " failed=" + fail);
process.exit(fail ? 1 : 0);
