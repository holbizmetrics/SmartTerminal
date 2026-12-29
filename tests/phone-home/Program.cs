using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using SmartTerminal.Services;
using static SmartTerminal.Services.PhoneHomeFiles;

int passed = 0, failed = 0;
void Check(string name, bool ok) { if (ok) passed++; else failed++; Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name); }
byte[] B(string s) => Encoding.UTF8.GetBytes(s);
string Hash(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

string root = Path.Combine(Path.GetTempPath(), "phone-home-test-" + Guid.NewGuid().ToString("N"));
string NewHome() { var h = Path.Combine(root, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(h); return h; }
string repo = Git("rev-parse --show-toplevel").Trim();
string shipped = File.ReadAllText(Path.Combine(repo, "phone-home", "SHIPPED-VERSIONS.txt"));

string home = NewHome(), noteFile = Path.Combine(home, "record.txt"), tool = Path.Combine(home, "tool.js");
string old = Hash(B("one\ntwo\n")) + "  tool.js\n";
Outcome Update(string contents, string list) => new PhoneHomeFiles(home, noteFile, list).Install("tool.js", B(contents));

Check("missing file: copied", Update("v1\n", "") == Outcome.Copied && File.ReadAllText(tool) == "v1\n");
Check("same version again: nothing to do", Update("v1\n", "") == Outcome.Current);
Check("next version over an unedited one: updated, by the record alone", Update("v2\n", "") == Outcome.Updated && File.ReadAllText(tool) == "v2\n");
File.WriteAllText(tool, "v2\nmy own line\n");
Check("edited file: kept", Update("v3\n", "") == Outcome.KeptEdited && File.ReadAllText(tool) == "v2\nmy own line\n");
Check("edited file: still kept the time after", Update("v3\n", "") == Outcome.KeptEdited);
File.WriteAllText(tool, "v3\n");
Check("edited back to a version that was never delivered here: kept when a newer one comes", Update("v4\n", "") == Outcome.KeptEdited);
Check("no half-written file stays behind", !Directory.EnumerateFiles(home, "*.app-update").Any());

home = NewHome(); noteFile = Path.Combine(home, "record.txt"); tool = Path.Combine(home, "tool.js");
File.WriteAllText(tool, "one\r\ntwo\r\n");
Check("install from before the record: updated, by the list, other line endings do not matter", Update("new\n", old) == Outcome.Updated);
home = NewHome(); noteFile = Path.Combine(home, "record.txt"); tool = Path.Combine(home, "tool.js");
File.WriteAllText(tool, "one\ntwo\n");
Check("the same without the list: kept (unknown counts as edited)", Update("new\n", "") == Outcome.KeptEdited);
Check("a version of ANOTHER file does not count", Update("new\n", old.Replace("tool.js", "other.js")) == Outcome.KeptEdited);

// The list has to know every version in the repo's history, or an old install stays old.
foreach (var name in new[] { "CLAUDE.md", "bus.cjs", "bus-http.cjs", "stpkg.js", "stpkg-termux.js", "tcat.js" })
{
    int versions = 0, unknown = 0;
    foreach (var commit in Git($"log --format=%h -- phone-home/{name}").Split('\n', StringSplitOptions.RemoveEmptyEntries))
    {
        byte[] bytes = GitBytes($"show {commit}:phone-home/{name}");
        if (bytes.Length == 0) continue;
        versions++;
        if (!shipped.Contains(Hash(bytes.Where(b => b != 13).ToArray()) + "  " + name)) unknown++;
    }
    Check($"list knows all {versions} committed versions of {name}", versions > 0 && unknown == 0);
}

if (args.Length > 0)   // real files from a phone: what would the next update do?
    foreach (var file in Directory.EnumerateFiles(args[0]))
    {
        home = NewHome(); var name = Path.GetFileName(file); File.Copy(file, Path.Combine(home, name));
        Console.WriteLine($"PHONE {name}: {new PhoneHomeFiles(home, Path.Combine(home, "r"), shipped).Install(name, File.ReadAllBytes(Path.Combine(repo, "phone-home", name)))}");
    }

Directory.Delete(root, true);
Console.WriteLine($"RECORD: phone-home passed={passed} failed={failed}");
return failed == 0 ? 0 : 1;

string Git(string arguments) => Encoding.UTF8.GetString(GitBytes(arguments));
byte[] GitBytes(string arguments)
{
    using var process = Process.Start(new ProcessStartInfo("git", arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
    process.ErrorDataReceived += (_, _) => { }; process.BeginErrorReadLine();
    using var memory = new MemoryStream(); process.StandardOutput.BaseStream.CopyTo(memory); process.WaitForExit();
    return process.ExitCode == 0 ? memory.ToArray() : [];
}
