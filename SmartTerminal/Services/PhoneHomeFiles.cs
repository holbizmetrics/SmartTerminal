using System.Security.Cryptography;

namespace SmartTerminal.Services;

/// <summary>
/// Decides, for one helper file in the user's home folder, whether an app update may replace it.
/// The rule: a file nobody edited is updated, an edited file is never touched.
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
    public enum Outcome { Copied, Updated, Current, KeptEdited }

    private readonly string _home;
    private readonly string _recordFile;
    private readonly HashSet<string> _delivered = new(StringComparer.Ordinal);

    /// <param name="shippedVersions">lines "sha256  name"; other lines are ignored</param>
    public PhoneHomeFiles(string home, string recordFile, string shippedVersions)
    {
        _home = home;
        _recordFile = recordFile;
        AddLines(shippedVersions);
        if (File.Exists(recordFile)) AddLines(File.ReadAllText(recordFile));
    }

    public Outcome Install(string name, byte[] bundled)
    {
        string target = Path.Combine(_home, name);
        string bundledKey = Key(name, bundled);
        Outcome outcome;
        if (!File.Exists(target)) outcome = Outcome.Copied;
        else
        {
            string presentKey = Key(name, File.ReadAllBytes(target));
            if (presentKey == bundledKey) outcome = Outcome.Current;
            else if (_delivered.Contains(presentKey)) outcome = Outcome.Updated;
            else return Outcome.KeptEdited;
        }
        // Noted BEFORE the file is written: if the app dies in between, the note is harmless,
        // while a delivered file without a note would count as edited from then on.
        if (_delivered.Add(bundledKey)) File.AppendAllText(_recordFile, bundledKey + "\n");
        if (outcome != Outcome.Current)
        {
            string half = target + ".app-update";
            File.WriteAllBytes(half, bundled);
            File.Move(half, target, overwrite: true);   // never a half-written tool
        }
        return outcome;
    }

    private void AddLines(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (fields.Length == 2 && fields[0].Length == 64) _delivered.Add(fields[0] + "  " + fields[1]);
        }
    }

    private static string Key(string name, byte[] contents) =>
        Convert.ToHexString(SHA256.HashData(contents.Where(b => b != (byte)'\r').ToArray())).ToLowerInvariant() + "  " + name;
}
