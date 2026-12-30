using System.Security.Cryptography;

namespace SmartTerminal.Services;

/// <summary>
/// Decides, for the helper files in the user's home folder, whether an app update may replace them.
/// The rule: a file nobody edited is updated, an edited file is never touched. Files that only work
/// together are one group: if one of them was edited, none of them is replaced. What was held back
/// lies beside the old file as "name.new", and Notices says so, once per version.
///
/// "Nobody edited it" means that its contents are a version the app delivered at some time: listed
/// in phone-home/SHIPPED-VERSIONS.txt, or noted in the record this class writes on every delivery.
/// Line endings do not count (the package is built on Windows, history is kept with LF).
///
/// Until 2026-12-29 only MISSING files were copied, so an update brought a new stpkg-termux.js
/// next to the old stpkg.js, and `stpkg plan` was an unknown command on the phone.
/// No Android types here on purpose: tests/phone-home runs it on a PC.
/// </summary>
public sealed class PhoneHomeFiles
{
    /// <summary>HeldBack = not edited itself, but it belongs to an edited one.</summary>
    public enum Outcome { Copied, Updated, Current, KeptEdited, HeldBack }

    private readonly string _home;
    private readonly string _recordFile;
    private readonly HashSet<string> _delivered = new(StringComparer.Ordinal);
    private readonly HashSet<string> _told = new(StringComparer.Ordinal);
    private readonly List<string> _notToldYet = new();

    /// <summary>What the user should read. Call NoticesShown() once it is on the screen.</summary>
    public List<string> Notices { get; } = new();

    /// <param name="shippedVersions">lines "sha256  name"; other lines are ignored</param>
    public PhoneHomeFiles(string home, string recordFile, string shippedVersions)
    {
        _home = home;
        _recordFile = recordFile;
        AddLines(shippedVersions);
        if (File.Exists(recordFile)) AddLines(File.ReadAllText(recordFile));
    }

    /// <summary>Installs files that only work together. One outcome per file, in the same order.</summary>
    public Outcome[] Install(params (string Name, byte[] Bundled)[] group)
    {
        var outcomes = group.Select(file => Judge(file.Name, file.Bundled)).ToArray();
        if (outcomes.Contains(Outcome.KeptEdited))
        {
            for (int i = 0; i < group.Length; i++)
                if (outcomes[i] is Outcome.Copied or Outcome.Updated) outcomes[i] = Outcome.HeldBack;
            HoldBack(group, outcomes);
            return outcomes;
        }
        for (int i = 0; i < group.Length; i++)
        {
            var (name, bundled) = group[i];
            string key = Key(name, bundled);
            // Noted BEFORE the file is written: if the app dies in between, the note is harmless,
            // while a delivered file without a note would count as edited from then on.
            if (_delivered.Add(key)) File.AppendAllText(_recordFile, key + "\n");
            if (outcomes[i] != Outcome.Current) Write(Path.Combine(_home, name), bundled);
        }
        return outcomes;
    }

    /// <summary>The notices were on the screen: do not show the same ones at the next start.</summary>
    public void NoticesShown()
    {
        foreach (var key in _notToldYet)
            if (_told.Add(key)) File.AppendAllText(_recordFile, "told " + key + "\n");
        _notToldYet.Clear();
        Notices.Clear();
    }

    private Outcome Judge(string name, byte[] bundled)
    {
        string target = Path.Combine(_home, name);
        if (!File.Exists(target)) return Outcome.Copied;
        string present = Key(name, File.ReadAllBytes(target));
        if (present == Key(name, bundled)) return Outcome.Current;
        return _delivered.Contains(present) ? Outcome.Updated : Outcome.KeptEdited;
    }

    private void HoldBack((string Name, byte[] Bundled)[] group, Outcome[] outcomes)
    {
        var held = group.Where((_, i) => outcomes[i] != Outcome.Current).ToArray();
        if (held.All(file => _told.Contains(Key(file.Name, file.Bundled)))) return;   // said before
        var beside = new List<string>();
        foreach (var (name, bundled) in held)
        {
            string key = Key(name, bundled), next = Path.Combine(_home, name + ".new");
            // A "name.new" that did not come from here is the user's own file.
            string? present = File.Exists(next) ? Key(name, File.ReadAllBytes(next)) : null;
            if (present == null || present == key || _told.Contains(present) || _delivered.Contains(present))
            {
                if (present != key) Write(next, bundled);
                beside.Add(name + ".new");
            }
            _notToldYet.Add(key);
        }
        string edited = string.Join(" and ", group.Where((_, i) => outcomes[i] == Outcome.KeptEdited).Select(file => file.Name));
        string others = string.Join(" and ", group.Where((_, i) => outcomes[i] == Outcome.HeldBack).Select(file => file.Name));
        Notices.Add($"{edited}: you edited it, so the app update left it alone."
            + (others == "" ? "" : $" {others} was held back too, they belong together.")
            + (beside.Count == 0 ? "" : $" New version beside it: {string.Join(", ", beside)}"));
    }

    private static void Write(string target, byte[] contents)
    {
        string half = target + ".app-update";
        File.WriteAllBytes(half, contents);
        File.Move(half, target, overwrite: true);   // never a half-written tool
    }

    private void AddLines(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (fields.Length == 2 && fields[0].Length == 64) _delivered.Add(fields[0] + "  " + fields[1]);
            if (fields.Length == 3 && fields[0] == "told") _told.Add(fields[1] + "  " + fields[2]);
        }
    }

    private static string Key(string name, byte[] contents) =>
        Convert.ToHexString(SHA256.HashData(contents.Where(b => b != (byte)'\r').ToArray())).ToLowerInvariant() + "  " + name;
}
