using SmartTerminal.Views;

namespace SmartTerminal;

public class App : Application
{
    private readonly TabbedTerminalPage _tabbedPage;

    // Wishlist P22 (2026-12-12): a session cannot tell whether a long gap was the app in the
    // background or just nobody typing. The app can: it logs each background period to
    // files/state/pauses.log as "<stopped epoch> <resumed epoch>", and the phone's Claude hook
    // (phone-home/st-gap-hook) reads it to say "resumed after 8 h 38 min (in the background 8 h 30 min)".
    private const int PauseLogKeepLines = 200;
    private DateTimeOffset? _stoppedAt;

    public App(TabbedTerminalPage tabbedPage)
    {
        _tabbedPage = tabbedPage;
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        // Multi-tab terminal — no NavigationPage wrapper
        var window = new Window(_tabbedPage);
        window.Stopped += (s, e) => _stoppedAt = DateTimeOffset.UtcNow;
        window.Resumed += (s, e) => LogPause();
        return window;
    }

    private void LogPause()
    {
        if (_stoppedAt is not DateTimeOffset stopped) return;   // resumed without a recorded stop
        _stoppedAt = null;
        try
        {
            string dir = Path.Combine(FileSystem.AppDataDirectory, "state");
            Directory.CreateDirectory(dir);
            string log = Path.Combine(dir, "pauses.log");
            var lines = File.Exists(log) ? File.ReadAllLines(log).ToList() : new List<string>();
            lines.Add($"{stopped.ToUnixTimeSeconds()} {DateTimeOffset.UtcNow.ToUnixTimeSeconds()}");
            if (lines.Count > PauseLogKeepLines) lines = lines.Skip(lines.Count - PauseLogKeepLines).ToList();
            File.WriteAllLines(log, lines);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"SmartTerminal: pause not logged: {ex.Message}");
        }
    }
}
