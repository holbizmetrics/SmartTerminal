using System.Text;
using SmartTerminal.Input;

// Replay of soft-keyboard call sequences against ImeTextReconciler.
//
// A step is one keyboard call:
//   "set:TEXT"     setComposingText(TEXT)
//   "commit:TEXT"  commitText(TEXT)
//   "finish"       finishComposingText()
//   "delete:N"     deleteSurroundingText(N, 0)
//   "enter"        a raw Enter key (the connection sends CR itself; modelled here)
//
// The expected value is everything the shell should receive, with <BS> for a
// backspace byte and <CR> for Enter.
//
// REAL traces were read call for call off a phone with `adb logcat -s STIME:D` (Debug builds print
// every call). DERIVED traces vary a real one. DESCRIBED traces are rebuilt from a written
// account of a device failure. ASSUMED traces are sequences nobody has recorded yet; they pin today's
// behaviour and say so in their name. When a keyboard misbehaves on a device: record
// the trace, add it here as REAL, watch it fail, then change the reconciler.

var traces = new List<(string Name, string[] Steps, string Expected)>
{
    // ---- REAL: SwiftKey on a Galaxy S10 5G, 2026-12-02. Each letter is its own commit.
    // Before the fix the shell received "l<CR>" and "e<CR><CR>" for these.
    ("REAL swiftkey: l, s, Enter",
        new[] { "finish", "commit:l", "finish", "commit:s", "finish", "enter" },
        "ls<CR>"),
    ("REAL swiftkey: exit Enter, then exit Enter again",
        new[] { "finish", "commit:e", "finish", "commit:x", "finish", "commit:i", "finish", "commit:t", "finish", "enter",
                "finish", "commit:e", "finish", "commit:x", "finish", "commit:i", "finish", "commit:t", "finish", "enter" },
        "exit<CR>exit<CR>"),
    ("DERIVED from the real swiftkey dialect: ls then backspace twice",
        new[] { "finish", "commit:l", "finish", "commit:s", "delete:1", "delete:1", "finish" },
        "ls<BS><BS>"),
    ("DERIVED from the real swiftkey dialect: the same letter twice (ll) is two letters, not a repeat",
        new[] { "finish", "commit:l", "finish", "commit:l" },
        "ll"),
    ("DERIVED from the real swiftkey dialect: backspace on an empty record still reaches the shell",
        new[] { "finish", "delete:1" },
        "<BS>"),

    ("REAL swiftkey swipe, 09:05 the same day: two swiped words, each a whole-word commit followed by a space commit",
        new[] { "finish", "commit:envío", "finish", "finish", "commit: ", "commit:help", "finish", "finish", "commit: " },
        "envío help "),

    // ---- REAL, later the same day, SwiftKey now in its composing dialect.
    // The keyboard re-opened a word that was already delivered and added one character:
    // "oous-5" means "oous-" (sent) plus a new "5". Before the fix the shell received
    // "claude-oous--5": the first 5 was held back and never sent.
    ("REAL swiftkey composing, 10:18: a re-opened word plus one new character (oous- then 5)",
        new[] { "set:c", "set:cl", "set:cla", "set:clau", "set:claud", "set:claude", "finish", "finish", "commit:-", "finish",
                "set:o", "set:oo", "set:oou", "set:oous", "finish", "finish", "commit:-",
                "set:oous-5", "finish", "finish", "commit:-", "finish", "set:5", "finish", "enter" },
        "claude-oous-5-5<CR>"),
    ("DERIVED from the 10:07 trace: backspace re-opens the delivered word one character shorter",
        new[] { "set:p", "set:pr", "set:pro", "set:prob", "set:probe", "finish", "restart",
                "set:prob", "set:pro" },
        "probe<BS><BS>"),
    // What the keyboard is told about the field. When this was "" after every word,
    // SwiftKey took each space for the start of a sentence and inserted "I" (9 times
    // in the 10:00-10:20 trace: commitText("I") and commitText(" ") 2 ms apart).
    ("REAL cause of the stray I: the field still holds /model after the connection restarts",
        new[] { "commit:/", "set:m", "set:mo", "set:mod", "set:mode", "set:model", "finish", "restart", "field?/model" },
        "/model"),
    ("DERIVED: the field follows backspaces and commits",
        new[] { "commit:l", "commit:s", "delete:1", "field?l", "commit:a", "bskey", "field?l" },
        "ls<BS>a<BS>"),
    ("DERIVED: a one-letter word typed after the same letter is new text, not a re-opened word",
        new[] { "set:a", "set:al", "finish", "commit: ", "set:l", "finish" },
        "al l"),
    ("DERIVED: the same whole word swiped twice arrives twice",
        new[] { "set:ls", "commit:ls ", "set:ls", "commit:ls " },
        "ls ls "),
    ("DERIVED: the keyboard marks the last word as its composing region, then shortens it",
        new[] { "commit:hello", "region:0:5", "set:hell", "set:help" },
        "hello<BS><BS>p"),

    // ---- DESCRIBED: the 2026-07-28/29 device failures, rebuilt from the prose of commits
    // 3ea42d6, 2821452, 4681f23; the replay corpus of that night was never committed).
    ("DESCRIBED july: live composing, then the keyboard re-commits the same word",
        new[] { "set:l", "set:ls", "finish", "commit:ls", "enter" },
        "ls<CR>"),
    ("DESCRIBED july: next word arrives carrying the previous one (ls -> lsmoc)",
        new[] { "set:l", "set:ls", "finish", "commit:ls", "enter",
                "set:lsm", "set:lsmo", "set:lsmoc" },
        "ls<CR>moc"),
    ("DESCRIBED july: a word from another app is restored into the field, then typing starts",
        new[] { "set:wireless", "set:wirelessl", "set:wirelessls" },
        "ls"),

    // ---- ASSUMED: not yet recorded on a device.
    ("ASSUMED swipe: whole word composed at once, then committed with a space",
        new[] { "set:hello", "commit:hello " },
        "hello "),
    ("ASSUMED swipe in the commit dialect: whole word committed at once, twice",
        new[] { "finish", "commit:hello ", "finish", "commit:world " },
        "hello world "),
    ("ASSUMED autocorrect rewrites an open word (teh -> the)",
        new[] { "set:t", "set:te", "set:teh", "commit:the" },
        "teh<BS><BS>he"),
    ("ASSUMED backspace inside an open word is reported as a shorter word",
        new[] { "set:a", "set:ab", "set:a", "delete:1" },
        "ab<BS>"),
    ("ASSUMED composed word, closed, then a space is committed",
        new[] { "set:l", "set:ls", "finish", "commit: " },
        "ls "),
    ("ASSUMED the same word typed twice on purpose in the composing dialect",
        new[] { "set:l", "set:ls", "commit:ls", "enter", "set:l", "set:ls", "commit:ls", "enter" },
        "ls<CR>ls<CR>"),
};

static string Replay(string[] steps)
{
    var received = new StringBuilder();
    var reconciler = new ImeTextReconciler(sent => received.Append(sent));
    foreach (var step in steps)
    {
        if (step.StartsWith("field?"))
        {
            var expectedField = step["field?".Length..];
            if (reconciler.FieldText != expectedField)
                received.Append($"<FIELD is [{reconciler.FieldText}], expected [{expectedField}]>");
            continue;
        }
        var separator = step.IndexOf(':');
        var call = separator < 0 ? step : step[..separator];
        var argument = separator < 0 ? "" : step[(separator + 1)..];
        switch (call)
        {
            case "set": reconciler.SetComposingText(argument); break;
            case "commit": reconciler.CommitText(argument); break;
            case "finish": reconciler.FinishComposingText(); break;
            case "delete": reconciler.DeleteSurroundingText(int.Parse(argument)); break;
            case "enter": reconciler.NoteLineKey(); received.Append('\r'); break;
            case "restart": reconciler.ConnectionRestarted(); break;
            case "bskey": reconciler.BackspaceKey(); break;
            case "region":
                var bounds = argument.Split(':');
                reconciler.SetComposingRegion(int.Parse(bounds[0]), int.Parse(bounds[1]));
                break;
            default: throw new InvalidOperationException($"unknown step '{step}'");
        }
    }
    return received.ToString().Replace("\x7f", "<BS>").Replace("\r", "<CR>");
}

int failed = 0;
foreach (var (name, steps, expected) in traces)
{
    var actual = Replay(steps);
    var passed = actual == expected;
    if (!passed) failed++;
    Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {name}");
    if (!passed) Console.WriteLine($"       expected [{expected}]\n       actual   [{actual}]");
}

// Control: the comparison itself must be able to say FAIL. A trace with a deliberately
// wrong expectation has to come back unequal, or every PASS above means nothing.
var controlActual = Replay(new[] { "finish", "commit:l", "finish", "commit:s" });
var controlCaught = controlActual != "l";
Console.WriteLine($"{(controlCaught ? "PASS" : "FAIL")} CONTROL a wrong expectation (the pre-fix output 'l') is reported as a mismatch");
if (!controlCaught) failed++;

// Control for the field assertion: a wrong expected field must show up as a mismatch.
var fieldControl = Replay(new[] { "commit:l", "field?WRONG" });
var fieldControlCaught = fieldControl.Contains("<FIELD is [l]");
Console.WriteLine($"{(fieldControlCaught ? "PASS" : "FAIL")} CONTROL a wrong expected field is reported inside the output");
if (!fieldControlCaught) failed++;

// ---- Paste markers: wrapped only while the program has asked for them ----
int pasteChecks = 0;
void PasteCheck(string name, bool ok)
{
    pasteChecks++;
    Console.WriteLine((ok ? "PASS " : "FAIL ") + "PASTE " + name);
    if (!ok) failed++;
}
{
    const string esc = "\u001b";
    var plainShell = new SmartTerminal.Input.BracketedPasteTracker();
    plainShell.ObserveOutput("$ ");
    PasteCheck("NEGATIVE: a shell that never asked gets the bare text (device 2026-12-02)",
        plainShell.Wrap("export A=1") == "export A=1");

    var asking = new SmartTerminal.Input.BracketedPasteTracker();
    asking.ObserveOutput("prompt" + esc + "[?2004h");
    PasteCheck("a program that switched the mode on gets the markers",
        asking.Wrap("x") == esc + "[200~x" + esc + "[201~");
    asking.ObserveOutput(esc + "[?2004l");
    PasteCheck("switching the mode off stops the markers", asking.Wrap("x") == "x");

    var split = new SmartTerminal.Input.BracketedPasteTracker();
    split.ObserveOutput("abc" + esc + "[?20");
    split.ObserveOutput("04h rest");
    PasteCheck("a switch cut across two output chunks is still seen", split.MarkersWanted);

    var both = new SmartTerminal.Input.BracketedPasteTracker();
    both.ObserveOutput(esc + "[?2004h middle " + esc + "[?2004l");
    PasteCheck("on then off in one chunk: the last switch wins", !both.MarkersWanted);
}

Console.WriteLine($"RECORD: traces={traces.Count} control=2 paste_checks={pasteChecks} failed={failed}");
return failed == 0 ? 0 : 1;
