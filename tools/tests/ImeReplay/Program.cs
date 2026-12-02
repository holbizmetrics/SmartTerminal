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

Console.WriteLine($"RECORD: traces={traces.Count} control=1 failed={failed}");
return failed == 0 ? 0 : 1;
