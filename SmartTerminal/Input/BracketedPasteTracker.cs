using System.Text;

namespace SmartTerminal.Input;

/// <summary>
/// Knows whether the program in the terminal has asked for paste markers.
///
/// A program that understands them (bash with readline, Claude Code) switches the mode on
/// with ESC[?2004h and off with ESC[?2004l. A paste may be wrapped in ESC[200~ ... ESC[201~
/// only while the mode is on. The paste button used to wrap always; in a tab running the
/// plain system shell the markers arrived as text and the pasted command failed
/// ("00~ANTHROPIC_BASE_URL=...: inaccessible or not found", seen on the device 2026-12-02).
///
/// Rule this class owns: the answer follows the LAST switch seen in the program's output,
/// including a switch that arrives split across two output chunks.
/// </summary>
public sealed class BracketedPasteTracker
{
    private const string SwitchOn = "\x1b[?2004h";
    private const string SwitchOff = "\x1b[?2004l";

    // The end of the previous chunk, kept so a switch cut in two is still recognised.
    private string _carriedTail = "";

    public bool MarkersWanted { get; private set; }

    /// <summary>Feed every chunk of program output, in order.</summary>
    public void ObserveOutput(string chunk)
    {
        if (string.IsNullOrEmpty(chunk)) return;
        string scanned = _carriedTail + chunk;

        int lastOn = scanned.LastIndexOf(SwitchOn, StringComparison.Ordinal);
        int lastOff = scanned.LastIndexOf(SwitchOff, StringComparison.Ordinal);
        if (lastOn >= 0 || lastOff >= 0)
            MarkersWanted = lastOn > lastOff;

        int keep = Math.Min(scanned.Length, SwitchOn.Length - 1);
        _carriedTail = scanned.Substring(scanned.Length - keep);
    }

    /// <summary>The text to send for a paste: wrapped only when the program asked for it.</summary>
    public string Wrap(string pastedText)
    {
        if (!MarkersWanted) return pastedText;
        var wrapped = new StringBuilder(pastedText.Length + 12);
        wrapped.Append("\x1b[200~").Append(pastedText).Append("\x1b[201~");
        return wrapped.ToString();
    }
}
