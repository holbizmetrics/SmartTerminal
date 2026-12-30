using SmartTerminal.Services;

namespace SmartTerminal.Views;

/// <summary>
/// Multi-tab terminal page. Each tab is an independent TerminalPage
/// with its own PTY session via PtyServiceFactory.
///
/// Tab bar at bottom with + button to add new tabs. Tap a tab to switch.
/// Closing (2026-12-10, operator: an exited tab "stays open and becomes useless"):
///   - the × on each tab closes it; if its program is still running, it asks first;
///   - a tab whose shell exits (`exit`) closes itself, unless the shell died within
///     <see cref="MinRunForAutoClose"/> of starting (then the message stays visible);
///   - closing the last tab opens a fresh one, so the app is never empty.
/// </summary>
public class TabbedTerminalPage : ContentPage
{
    private readonly IPtyServiceFactory _factory;
    private readonly List<TabSession> _sessions = new();
    private int _activeIndex = -1;
    private readonly Grid _rootLayout;
    private readonly HorizontalStackLayout _tabBar;
    private readonly ContentView _terminalContainer;
    private int _tabCounter = 0;

    // Free-space warning (operator 2026-12-11: "could maybe even be stated on the tab").
    // Hidden while space is fine; amber below LowSpaceBytes, red below CriticalSpaceBytes.
    // The thresholds are the session's proposal, not measured needs: a claude-update alone
    // needs about 900 MB, and the phone was at 99 % full on 2026-12-08.
    private const long LowSpaceBytes = 2L * 1024 * 1024 * 1024;
    private const long CriticalSpaceBytes = 500L * 1024 * 1024;
    private static readonly TimeSpan SpaceCheckInterval = TimeSpan.FromSeconds(60);
    private readonly Button _spaceWarning;

    // A shell that ends sooner than this after starting failed to start; its tab stays open
    // so the error is readable (and a dying last tab cannot reopen itself in a loop).
    private static readonly TimeSpan MinRunForAutoClose = TimeSpan.FromSeconds(2);

    private class TabSession
    {
        public string Title { get; set; } = "";
        public IPtyService Pty { get; set; } = null!;
        public SmartTerminalView Terminal { get; set; } = null!;
        public Button TabButton { get; set; } = null!;
        public View TabChip { get; set; } = null!;     // title button + × button, as one item
        public DateTime StartedUtc { get; set; }
        public bool Closed { get; set; }
    }

    public TabbedTerminalPage(IPtyServiceFactory factory)
    {
        _factory = factory;
        BackgroundColor = Color.FromArgb("#1a1a2e");

        // Root layout: terminal on top, tab bar at bottom
        _rootLayout = new Grid
        {
            RowDefinitions =
            {
                new RowDefinition(GridLength.Star),    // terminal
                new RowDefinition(new GridLength(40)),  // tab bar
            },
        };

        // Terminal container
        _terminalContainer = new ContentView
        {
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill,
        };
        Grid.SetRow(_terminalContainer, 0);
        _rootLayout.Add(_terminalContainer);

        // Tab bar
        var tabBarScroll = new ScrollView
        {
            Orientation = ScrollOrientation.Horizontal,
            HorizontalOptions = LayoutOptions.Fill,
            BackgroundColor = Color.FromArgb("#0f0f23"),
        };

        _tabBar = new HorizontalStackLayout
        {
            Spacing = 4,
            Padding = new Thickness(4, 2),
        };

        // "+" button
        var addButton = new Button
        {
            Text = "+",
            FontSize = 18,
            WidthRequest = 40,
            HeightRequest = 36,
            BackgroundColor = Color.FromArgb("#2a2a4a"),
            TextColor = Color.FromArgb("#53b3cb"),
            CornerRadius = 4,
            Padding = 0,
        };
        addButton.Clicked += (s, e) => AddTab();
        _tabBar.Add(addButton);

        tabBarScroll.Content = _tabBar;

        // The warning sits OUTSIDE the scrolling tab strip, at the right edge, so many tabs
        // cannot push it out of sight.
        _spaceWarning = new Button
        {
            IsVisible = false,
            FontSize = 12,
            HeightRequest = 36,
            CornerRadius = 4,
            Padding = new Thickness(8, 0),
            Margin = new Thickness(0, 2, 4, 2),
            BackgroundColor = Color.FromArgb("#2a2a4a"),
        };
        _spaceWarning.Clicked += async (s, e) =>
        {
            var free = FreeSpaceBytes();
            await DisplayAlert("Phone storage is low",
                $"{(free is long f ? FormatGb(f) : "Unknown")} free. A full phone can stop programs from " +
                "saving their work, and a Claude Code update needs about 900 MB. Free some space in " +
                "Android's storage settings.", "OK");
        };

        var tabBarRow = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto) },
            BackgroundColor = Color.FromArgb("#0f0f23"),
        };
        tabBarRow.Add(tabBarScroll, 0, 0);
        tabBarRow.Add(_spaceWarning, 1, 0);
        Grid.SetRow(tabBarRow, 1);
        _rootLayout.Add(tabBarRow);

        UpdateSpaceWarning();
        Dispatcher.StartTimer(SpaceCheckInterval, () => { UpdateSpaceWarning(); return true; });

        Content = _rootLayout;

        // Start with one tab
        AddTab();
    }

    private void AddTab()
    {
        _tabCounter++;
        var title = $"Term {_tabCounter}";

        var pty = _factory.Create();
        var terminal = new SmartTerminalView
        {
            HorizontalOptions = LayoutOptions.Fill,
            VerticalOptions = LayoutOptions.Fill,
        };

        var tabButton = new Button
        {
            Text = title,
            FontSize = 12,
            HeightRequest = 36,
            MinimumWidthRequest = 80,
            BackgroundColor = Color.FromArgb("#1a1a3e"),
            TextColor = Color.FromArgb("#e0e0e0"),
            CornerRadius = 4,
            Padding = new Thickness(8, 0),
        };

        var closeButton = new Button
        {
            Text = "×",
            FontSize = 16,
            WidthRequest = 32,
            HeightRequest = 36,
            BackgroundColor = Color.FromArgb("#1a1a3e"),
            TextColor = Color.FromArgb("#a0a0b0"),
            CornerRadius = 4,
            Padding = 0,
        };
        var chip = new HorizontalStackLayout { Spacing = 0, Children = { tabButton, closeButton } };

        var session = new TabSession
        {
            Title = title,
            Pty = pty,
            Terminal = terminal,
            TabButton = tabButton,
            TabChip = chip,
        };
        _sessions.Add(session);

        // Switch and close by the session itself: positions shift once tabs can close.
        tabButton.Clicked += (s, e) => SwitchToTab(session);
        closeButton.Clicked += async (s, e) => await CloseTabAsync(session, askIfRunning: true);

        // Insert before the "+" button
        _tabBar.Insert(_tabBar.Count - 1, chip);

        // Per-tab line buffer for the no-TTY case (pipe shell / no shell). A real
        // PTY does its own echo + line discipline, so we bypass this for it.
        var lineBuf = new System.Text.StringBuilder();

        // Set once the shell was started; together with !IsRunning it means "the shell is gone".
        var shellStarted = false;
        var deadNoticeShown = false;

        // Wire terminal ↔ PTY
        terminal.InputReceived += async (data) =>
        {
            // The shell ended or never started: echoing keys here would look like a working
            // terminal that silently runs nothing (operator 2026-12-10: the tab "becomes useless";
            // Astra/Codex review 2026-12-11). Say so once, and drop the keys.
            if (shellStarted && !pty.IsRunning)
            {
                if (!deadNoticeShown)
                {
                    deadNoticeShown = true;
                    terminal.WriteOutput?.Invoke(
                        "\r\n\x1b[33m[No shell is running in this tab. Tap × to close it, or + for a new tab.]\x1b[0m\r\n");
                }
                return;
            }

            // Real PTY (cooked mode) echoes + line-edits itself — just forward.
            if (pty.IsRunning && pty.EchoesInput)
            {
                await pty.WriteAsync(data);
                return;
            }

            // Pipe shell or no shell: the app provides echo + line editing.
            // Echo so text persists; on Enter, send the assembled line to the
            // shell (if any); handle backspace against the buffer.
            foreach (var c in data)
            {
                if (c == '\r' || c == '\n')
                {
                    terminal.WriteOutput?.Invoke("\r\n");
                    if (pty.IsRunning)
                        await pty.WriteAsync(lineBuf.ToString() + "\n");
                    lineBuf.Clear();
                }
                else if (c == '\x7f' || c == '\b')
                {
                    if (lineBuf.Length > 0)
                    {
                        lineBuf.Length--;
                        terminal.WriteOutput?.Invoke("\b \b");
                    }
                }
                else
                {
                    lineBuf.Append(c);
                    terminal.WriteOutput?.Invoke(c.ToString());
                }
            }
        };

        terminal.SizeChanged += (cols, rows) =>
        {
            if (pty.IsRunning)
                pty.Resize(rows, cols);
        };

        terminal.TerminalReady += async (cols, rows) =>
        {
            // "ready" fires again if the WebView ever reloads (renderer restart,
            // handler reconnect). Restarting the shell then would kill a live
            // session and reprint the banner — duplicate text with a dead claude
            // underneath. Re-sync the surviving shell's size instead.
            if (shellStarted)
            {
                if (pty.IsRunning) pty.Resize(rows, cols);
                return;
            }
            shellStarted = true;
            if (SpaceIsLow(out var freeNow))
                terminal.WriteOutput?.Invoke(
                    $"\x1b[33m[Low storage: {FormatGb(freeNow)} free. Tap the warning at the bottom right for details.]\x1b[0m\r\n");

            var shell = FindShell();
            terminal.WriteOutput?.Invoke(
                $"\x1b[36m{title}\x1b[0m — {shell}\r\n" +
                "\x1b[90mInline media: tcat <file.mmd|svg|png|mp3> (OSC 1338)\x1b[0m\r\n\r\n");
#if ANDROID
            if (NodeRuntimeService.HelperFiles is { Notices.Count: > 0 } helperFiles && terminal.WriteOutput != null)
            {
                foreach (var notice in helperFiles.Notices)
                    terminal.WriteOutput.Invoke($"\x1b[33m[{notice}]\x1b[0m\r\n");
                try { helperFiles.NoticesShown(); }
                catch (Exception ex) { Android.Util.Log.Warn("SmartTerminal", $"notice not recorded, it will come again: {ex.Message}"); }
            }
#endif
            session.StartedUtc = DateTime.UtcNow;
            await pty.StartAsync(shell, rows, cols);

#if ANDROID
            // Keep-alive: without the foreground service this app is a plain cached app
            // the moment the user switches away, and Android applies its background CPU
            // limit to it. Seen on the device 2026-12-02 10:33: "Killing
            // com.holger.smartterminal (adj 910): Caused by child process: excessive cpu
            // ... limit=25" -- Claude Code working in the background got the whole app
            // killed. TerminalPage started this service; the tabbed page never did.
            // Starting it again for a second tab is harmless (same service instance).
            try
            {
                SmartTerminal.Platforms.Android.Services.TerminalForegroundService.Start(
                    Platform.CurrentActivity!);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error("SmartTerminal", $"keep-alive service did not start: {ex.Message}");
            }
#endif
        };

        pty.OutputReceived += (data) =>
        {
            MainThread.BeginInvokeOnMainThread(() =>
            {
                terminal.WriteOutput?.Invoke(data);
            });
        };

        pty.ProcessExited += (code) =>
        {
            MainThread.BeginInvokeOnMainThread(async () =>
            {
                if (session.Closed) return;   // closed by × (Stop() ends the shell too)
                UpdateKeepAlive();            // this may have been the last running shell
                var ran = DateTime.UtcNow - session.StartedUtc;
                if (ran >= MinRunForAutoClose)
                {
                    await CloseTabAsync(session, askIfRunning: false);
                    return;
                }
                terminal.WriteOutput?.Invoke(
                    $"\r\n\x1b[33m[Tab '{title}' exited: {code} after {ran.TotalSeconds:0.0} s; tap × to close]\x1b[0m\r\n");
                tabButton.TextColor = Color.FromArgb("#666666");
            });
        };

        // Switch to new tab
        SwitchToTab(session);
    }

    private async Task CloseTabAsync(TabSession session, bool askIfRunning)
    {
        if (session.Closed) return;
        if (askIfRunning && session.Pty.IsRunning)
        {
            bool close = await DisplayAlert("Close this tab?",
                $"'{session.Title}' is still running. Closing ends its program.", "Close", "Cancel");
            if (!close || session.Closed) return;
        }
        session.Closed = true;

        int position = _sessions.IndexOf(session);
        bool wasActive = position == _activeIndex;
        _sessions.Remove(session);
        _tabBar.Remove(session.TabChip);
        try
        {
            session.Pty.Stop();
            if (session.Pty is IDisposable disposable) disposable.Dispose();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"SmartTerminal: closing '{session.Title}': {ex.Message}");
        }
        UpdateKeepAlive();            // the closed tab is out of _sessions already

        if (_sessions.Count == 0)
        {
            _activeIndex = -1;
            AddTab();                 // never leave the app without a tab
            return;
        }
        if (wasActive)
        {
            _activeIndex = -1;
            SwitchToTab(_sessions[Math.Min(position, _sessions.Count - 1)]);
        }
        else if (position < _activeIndex)
        {
            _activeIndex--;           // the active tab moved one place left
        }
    }

    private void SwitchToTab(TabSession session)
    {
        int index = _sessions.IndexOf(session);
        if (index < 0) return;

        // Deactivate old tab
        if (_activeIndex >= 0 && _activeIndex < _sessions.Count)
        {
            _sessions[_activeIndex].TabButton.BackgroundColor = Color.FromArgb("#1a1a3e");
        }

        // Activate new tab
        _activeIndex = index;
        session.TabButton.BackgroundColor = Color.FromArgb("#e94560");
        _terminalContainer.Content = session.Terminal;

        // The freshly attached terminal's input overlay has no focus yet —
        // without this, typing is dead after every tab switch until a tap.
        session.Terminal.FocusTerminal?.Invoke();
    }

    private static string FindShell()
    {
        string[] candidates = {
            "/data/data/com.termux/files/usr/bin/bash",
            "/data/data/com.termux/files/usr/bin/sh",
            "/system/bin/sh",
            "/bin/sh"
        };
        foreach (var shell in candidates)
        {
            if (File.Exists(shell)) return shell;
        }
        return "/system/bin/sh";
    }

    // NO OnDisappearing teardown, deliberately (same fix as 96f6741 on the old TerminalPage,
    // which this page had kept: Astra/Codex review 2026-12-11). MAUI can raise OnDisappearing
    // when the app is backgrounded, and stopping every PTY there would end all sessions on an
    // app switch -- the opposite of what the keep-alive service is for. Sessions end when their
    // tab is closed (CloseTabAsync) or their shell exits.

    /// <summary>
    /// Keep the "Terminal session running" notification true: start the keep-alive service while
    /// any tab has a running shell, stop it (and its notification) when none has. Before this the
    /// notification stayed after the last shell had ended (Astra/Codex review 2026-12-11).
    /// </summary>
    private void UpdateKeepAlive()
    {
#if ANDROID
        try
        {
            var context = Platform.CurrentActivity ?? global::Android.App.Application.Context;
            if (_sessions.Any(s => !s.Closed && s.Pty.IsRunning))
                SmartTerminal.Platforms.Android.Services.TerminalForegroundService.Start(context);
            else
            {
                SmartTerminal.Platforms.Android.Services.TerminalForegroundService.Stop(context);
                SmartTerminal.Platforms.Android.Services.JobWakeLock.ReleaseAll(); // no shell, no job
            }
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Error("SmartTerminal", $"keep-alive update failed: {ex.Message}");
        }
#endif
    }

    /// <summary>Free bytes on the volume holding the app's files, or null if it cannot be read.</summary>
    private static long? FreeSpaceBytes()
    {
        try
        {
#if ANDROID
            var stat = new global::Android.OS.StatFs(FileSystem.AppDataDirectory);
            return stat.AvailableBytes;
#else
            return new DriveInfo(Path.GetPathRoot(FileSystem.AppDataDirectory)!).AvailableFreeSpace;
#endif
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"SmartTerminal: free space not readable: {ex.Message}");
            return null;   // unknown is NOT "plenty": the warning stays as it was
        }
    }

    private static bool SpaceIsLow(out long free)
    {
        free = FreeSpaceBytes() ?? long.MaxValue;
        return free < LowSpaceBytes;
    }

    private static string FormatGb(long bytes) =>
        bytes >= 1024L * 1024 * 1024 ? $"{bytes / (1024.0 * 1024 * 1024):0.0} GB" : $"{bytes / (1024 * 1024)} MB";

    private void UpdateSpaceWarning()
    {
        var free = FreeSpaceBytes();
        if (free is not long f) return;          // unreadable: leave the warning as it was
        if (f >= LowSpaceBytes) { _spaceWarning.IsVisible = false; return; }
        bool critical = f < CriticalSpaceBytes;
        _spaceWarning.Text = $"⚠ {FormatGb(f)} free";
        _spaceWarning.TextColor = critical ? Color.FromArgb("#ff5555") : Color.FromArgb("#ffb000");
        _spaceWarning.IsVisible = true;
    }
}
