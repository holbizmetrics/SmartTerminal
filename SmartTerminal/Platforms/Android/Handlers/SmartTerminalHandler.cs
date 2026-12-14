#if ANDROID
using Android.Content;
using Android.Graphics;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Webkit;
using Android.Widget;
using Microsoft.Maui.Handlers;
using SmartTerminal.Views;
using System.Text;
using WebView = Android.Webkit.WebView;

namespace SmartTerminal.Platforms.Android.Handlers;

/// <summary>
/// Android handler for SmartTerminalView.
///
/// Architecture:
///   FrameLayout
///     ├── WebView (xterm.js rendering — fills entire view)
///     └── SmartInputEditText (invisible overlay — catches SwiftKey commitText)
///
/// The WebView renders the terminal. The invisible EditText steals focus and
/// captures all keyboard input including SwiftKey predictions. Input is forwarded
/// to xterm.js via EvaluateJavascript, which then sends it through the normal
/// xterm.js → C# → PTY pipeline.
/// </summary>
/// <summary>
/// FrameLayout that re-measures its children against its own laid-out size.
/// MAUI arranges a custom handler's platform view by calling Layout() directly,
/// without an Android measure pass — so MatchParent children (the WebView) never
/// get measured against the real size and collapse to 0x0. Forcing MeasureChildren
/// in OnLayout makes them fill correctly.
/// </summary>
internal sealed class TerminalFrameLayout : FrameLayout
{
    public TerminalFrameLayout(Context context) : base(context) { }

    protected override void OnLayout(bool changed, int left, int top, int right, int bottom)
    {
        var w = right - left;
        var h = bottom - top;
        if (w > 0 && h > 0)
        {
            // Force-measure children to the real frame size — without this the
            // WebView collapses to 0x0 and the terminal is a gray screen.
            //
            // MARGIN-AWARE ON PURPOSE: ViewGroup.MeasureChildren() ignores
            // margins, so the earlier margin-blind version silently overrode the
            // WebView's BottomMargin (= the extra-keys bar height) with the FULL
            // frame height. The WebView then reported the full height to
            // xterm.js, FitAddon derived ~2-3 rows too many, the PTY was told
            // that row count via TIOCSWINSZ — and those last rows rendered
            // underneath the opaque keys bar. Every full-screen TUI lost its
            // bottom lines there: micro's status bar, and the bottom of Claude
            // Code's Ink frame. The 0x0 fix and the keys-bar margin were added
            // at different times for different reasons; this is where they
            // collided.
            for (int i = 0; i < ChildCount; i++)
            {
                var child = GetChildAt(i);
                if (child is null || child.Visibility == ViewStates.Gone) continue;

                var mlp = child.LayoutParameters as ViewGroup.MarginLayoutParams;
                var horizontalMargin = mlp is null ? 0 : mlp.LeftMargin + mlp.RightMargin;
                var verticalMargin = mlp is null ? 0 : mlp.TopMargin + mlp.BottomMargin;

                MeasureChild(
                    child,
                    MeasureSpec.MakeMeasureSpec(Math.Max(0, w - horizontalMargin), MeasureSpecMode.Exactly),
                    MeasureSpec.MakeMeasureSpec(Math.Max(0, h - verticalMargin), MeasureSpecMode.Exactly));
            }
        }
        base.OnLayout(changed, left, top, right, bottom);
    }
}

public class SmartTerminalHandler : ViewHandler<SmartTerminalView, FrameLayout>
{
    private WebView? _webView;
    private SmartInputEditText? _inputOverlay;
    private ExtraKeysBar? _extraKeysBar;
    private SmartTerminalView? _termView;
    private bool _htmlLoaded;
    private bool _selectMode;

	public static IPropertyMapper<SmartTerminalView, SmartTerminalHandler> Mapper =
		new PropertyMapper<SmartTerminalView, SmartTerminalHandler>(ViewMapper);

	public SmartTerminalHandler() : base(Mapper) { }

    protected override FrameLayout CreatePlatformView()
    {
        var context = Context!;
        var density = context.Resources!.DisplayMetrics!.Density;
        var frame = new TerminalFrameLayout(context);

        var extraKeysHeight = (int)(42 * density);

        // 1. WebView — fills view except extra keys bar at bottom
        _webView = new WebView(context);
        var webViewLp = new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent);
        webViewLp.BottomMargin = extraKeysHeight;
        _webView.LayoutParameters = webViewLp;

        var settings = _webView.Settings;
        settings.JavaScriptEnabled = true;
        settings.DomStorageEnabled = true;
        settings.AllowFileAccess = true;
        settings.AllowContentAccess = true;
        settings.AllowFileAccessFromFileURLs = false;
        settings.AllowUniversalAccessFromFileURLs = false;
        settings.MediaPlaybackRequiresUserGesture = false;

        _webView.SetBackgroundColor(global::Android.Graphics.Color.ParseColor("#1a1a2e"));

        // Custom clients for JS↔C# communication
        _webView.SetWebViewClient(new TerminalWebViewClient());
        _webView.SetWebChromeClient(new TerminalChromeClient(this));

        frame.AddView(_webView);

        // The WebView must never take View focus: it competes with the input
        // overlay as IME target (WebView.OnTouchEvent re-grabs focus after every
        // tap), and xterm's hidden textarea + Android WebView IME composition is
        // unreliable — the "sometimes I can't type" state. Touch (scroll, taps,
        // rich-overlay clicks) works without focusability. Re-enabled temporarily
        // while the select-text overlay is open (see "selectmode" message).
        _webView.Focusable = false;
        _webView.FocusableInTouchMode = false;

        // 2. SmartInputEditText — tiny (1x1), captures keyboard input via InputConnection.
        //    Must NOT be fullscreen — that blocks all touch events to the WebView.
        _inputOverlay = new SmartInputEditText(context, OnSmartInput);
        _inputOverlay.LayoutParameters = new FrameLayout.LayoutParams(1, 1);
        _inputOverlay.SetBackgroundColor(global::Android.Graphics.Color.Transparent);
        _inputOverlay.SetTextColor(global::Android.Graphics.Color.Transparent);
        _inputOverlay.SetCursorVisible(false);
        _inputOverlay.Alpha = 0f;
        _inputOverlay.WindowFocusChanged += OnOverlayWindowFocusChanged;

        // Focus guardian: outside select-text mode, nothing in this app
        // legitimately holds focus except the overlay (tab buttons are
        // click-only). If focus drifts anyway (MAUI chrome, late layout),
        // take it back — "focus gets lost sometimes" becomes "never".
        _inputOverlay.FocusChange += (s, e) =>
        {
            if (!e.HasFocus && !_selectMode)
            {
                _inputOverlay?.Post(() =>
                {
                    if (!_selectMode) _inputOverlay?.RequestFocus();
                });
            }
        };

        frame.AddView(_inputOverlay);

        // Tap on terminal area → focus EditText to show/keep soft keyboard
        _webView.Touch += (sender, e) =>
        {
            if (e.Event?.Action == MotionEventActions.Down && _inputOverlay != null)
            {
                ShowKeyboard();
            }
            e.Handled = false; // let WebView handle touch too (scroll, select)
        };

        // 3. ExtraKeysBar — anchored at bottom, above soft keyboard
        _extraKeysBar = new ExtraKeysBar(context, OnExtraKeyInput, OnPasteRequested, OnCopyRequested, OnScrollRequested);
        var barLp = new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            extraKeysHeight,
            GravityFlags.Bottom);
        _extraKeysBar.LayoutParameters = barLp;

        frame.AddView(_extraKeysBar);

        return frame;
    }

    // A WebView-backed terminal wants ALL available space, but a bare custom MAUI
    // View is sized to its DESIRED height — which collapses (the WebView child is
    // MatchParent and contributes nothing to desired size). Fill when the
    // constraint is finite; never collapse to 0 on an infinite constraint (fall
    // back to base measurement). Logged so we can see what MAUI actually passes.
    public override Size GetDesiredSize(double widthConstraint, double heightConstraint)
    {
        if (!double.IsInfinity(widthConstraint) && !double.IsInfinity(heightConstraint))
            return new Size(widthConstraint, heightConstraint);
        return base.GetDesiredSize(widthConstraint, heightConstraint);
    }

    protected override void ConnectHandler(FrameLayout platformView)
    {
        base.ConnectHandler(platformView);
        _termView = VirtualView;

        // Wire up C# → WebView output methods
        _termView.WriteOutput = WriteToTerminal;
        _termView.ResizeTerminal = ResizeTerminal;
        _termView.FitTerminal = FitTerminal;
        _termView.FocusTerminal = FocusTerminal;

        // Load terminal AFTER the view is laid out — WebView needs real dimensions
        // to render content. Loading in CreatePlatformView is too early.
        if (_webView != null)
        {
            _webView.ViewTreeObserver!.GlobalLayout += OnFirstLayout;
        }
    }

    private void OnFirstLayout(object? sender, EventArgs e)
    {
        if (_webView == null || _htmlLoaded) return;

        var w = _webView.Width;
        var h = _webView.Height;

        // Wait until the WebView actually has non-zero dimensions. GlobalLayout
        // fires repeatedly; load exactly once, when the view is genuinely sized.
        // (Previously this gave up after a single 200ms retry and loaded at 0x0,
        // so xterm.js rendered into a zero-height surface — nothing was visible.)
        if (w > 0 && h > 0)
        {
            _htmlLoaded = true;
            _webView.ViewTreeObserver!.GlobalLayout -= OnFirstLayout;
            _webView.LoadUrl("file:///android_asset/terminal.html");
            System.Diagnostics.Debug.WriteLine($"[SmartTerminal] Loaded terminal.html at {w}x{h}");
        }
        else
        {
            System.Diagnostics.Debug.WriteLine($"[SmartTerminal] WebView not yet sized: {w}x{h}, waiting...");
        }
    }

    protected override void DisconnectHandler(FrameLayout platformView)
    {
        _termView = null;
        _webView?.Destroy();
        _webView = null;
        if (_inputOverlay != null)
            _inputOverlay.WindowFocusChanged -= OnOverlayWindowFocusChanged;
        _inputOverlay = null;
        _extraKeysBar = null;
        _htmlLoaded = false;
        base.DisconnectHandler(platformView);
    }

    // --- C# → WebView ---

    private readonly SmartTerminal.Input.BracketedPasteTracker _pasteMode = new();

    private void WriteToTerminal(string data)
    {
        lock (_pasteMode) _pasteMode.ObserveOutput(data);
        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(data));
        MainThread.BeginInvokeOnMainThread(() =>
        {
            _webView?.EvaluateJavascript($"termWrite(\"{base64}\")", null);
        });
    }

    private void ResizeTerminal(int cols, int rows)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            _webView?.EvaluateJavascript($"termResize({cols},{rows})", null);
        });
    }

    private void FitTerminal()
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            _webView?.EvaluateJavascript("termFit()", null);
        });
    }

    private void FocusTerminal()
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_inputOverlay == null) return;

            // Cold start: the terminal's "ready" event routinely arrives before
            // the Activity window has focus (splash transition still running) —
            // showing then is a silent no-op (the historical tap-every-launch
            // annoyance). No flag needed: OnOverlayWindowFocusChanged shows on
            // EVERY focus gain, so the cold-start case is covered by the event.
            if (_inputOverlay.HasWindowFocus)
            {
                ShowKeyboard();
            }
        });
    }

    private void OnOverlayWindowFocusChanged(bool hasFocus)
    {
        // Every window-focus gain (launch, return from another app) re-arms the
        // keyboard — merged trigger semantics from the on-device fix (f00c39e).
        if (hasFocus)
        {
            // Post: let the window settle one frame before requesting the IME.
            _inputOverlay?.Post(ShowKeyboard);
            // Second assert AFTER MAUI's own initial focus assignment: on cold
            // start MAUI hands focus to page chrome a beat after window focus,
            // silently unbinding the IME from the overlay (keyboard visible,
            // keystrokes landing nowhere). Going last wins that race.
            _inputOverlay?.PostDelayed(ShowKeyboard, 400);
        }
    }

    /// <summary>
    /// Focus the input overlay and show the soft keyboard, reliably.
    /// ShowSoftInput(Forced) is deprecated and increasingly a no-op; on API 30+
    /// the WindowInsetsController path is the one that actually works — including
    /// after the user explicitly dismissed the keyboard (where ShowFlags.Implicit
    /// is ignored by the system).
    /// </summary>
    private void ShowKeyboard()
    {
        if (_inputOverlay == null) return;
        _inputOverlay.RequestFocus();

        var imm = (InputMethodManager?)Context?.GetSystemService(Context.InputMethodService);

        // Empty the overlay's editable before (re)binding so the IME re-syncs to
        // a blank field — half of the "another app's word bled in" defence; the
        // other half is SmartInputConnection's stale-restore guard.
        _inputOverlay.Text = string.Empty;

        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            _inputOverlay.WindowInsetsController?.Show(WindowInsets.Type.Ime());
        }
        else
        {
            imm?.ShowSoftInput(_inputOverlay, ShowFlags.Implicit);
        }

        // Rebind the IME's input connection to the overlay EXPLICITLY. A visible
        // keyboard is not a bound keyboard: at cold start the IME could show
        // while still connected to whatever held focus a frame earlier — the
        // "keyboard is up but typing lands nowhere until I tap" state.
        imm?.RestartInput(_inputOverlay);
    }

    // --- SmartInputEditText → xterm.js ---

    /// <summary>
    /// Called when the SmartInputEditText captures input from SwiftKey or any keyboard.
    /// Applies sticky modifiers (Ctrl/Alt) from the extra keys bar, then forwards
    /// to xterm.js which handles the terminal emulation.
    /// </summary>
    private void OnSmartInput(string text)
    {
        var modified = _extraKeysBar?.ApplyModifiers(text) ?? text;
        _termView?.RaiseInputReceived(modified);
    }

    /// <summary>
    /// Called when a key on the extra keys bar is tapped (Esc, Tab, arrows, symbols).
    /// These bypass the soft keyboard entirely.
    /// </summary>
    private void OnExtraKeyInput(string sequence)
    {
        _termView?.RaiseInputReceived(sequence);
    }

    /// <summary>
    /// Called when the Paste button on the extra keys bar is tapped.
    /// Smart paste: detects clipboard content type.
    /// - Text → bracketed paste into terminal
    /// - Image → save to cache file, inject file path into terminal
    /// This enables pasting screenshots directly into Claude Code.
    /// </summary>
    private void OnPasteRequested()
    {
        try
        {
            var clipboard = (global::Android.Content.ClipboardManager?)
                Context?.GetSystemService(Context.ClipboardService);
            var clip = clipboard?.PrimaryClip;
            // Every way out of this method says why. A paste that does nothing and
            // logs nothing cannot be diagnosed (2026-12-02). Lengths only, never content.
            if (clipboard == null) { PasteTrace("no clipboard service"); return; }
            if (clip == null) { PasteTrace($"clipboard returned no clip (hasPrimaryClip={clipboard.HasPrimaryClip})"); return; }
            if (clip.ItemCount == 0) { PasteTrace("clip has 0 items"); return; }

            var item = clip.GetItemAt(0);
            if (item == null) { PasteTrace("clip item 0 is null"); return; }

            // Check for image content first
            var uri = item.Uri;
            if (uri != null && clip.Description != null)
            {
                for (int i = 0; i < clip.Description.MimeTypeCount; i++)
                {
                    var mime = clip.Description.GetMimeType(i);
                    if (mime != null && mime.StartsWith("image/"))
                    {
                        var path = SaveClipboardImage(uri, mime);
                        if (path != null)
                        {
                            // Inject the file path into the terminal
                            var safePath = SanitizePasteContent(path);
                            string bracketed; lock (_pasteMode) bracketed = _pasteMode.Wrap(safePath);
                            _termView?.RaiseInputReceived(bracketed);
                            return;
                        }
                    }
                }
            }

            // Fall back to text paste
            var text = item.CoerceToText(Context)?.ToString();
            if (!string.IsNullOrEmpty(text))
            {
                var safeText = SanitizePasteContent(text);
                string bracketed; bool markers;
                lock (_pasteMode) { bracketed = _pasteMode.Wrap(safeText); markers = _pasteMode.MarkersWanted; }
                _termView?.RaiseInputReceived(bracketed);
                PasteTrace($"sent {safeText.Length} characters (markers={markers}, view attached={_termView != null})");
            }
            else
            {
                PasteTrace("clip item has no text");
            }
        }
        catch (Exception ex)
        {
            PasteTrace($"FAILED: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void PasteTrace(string message) => global::Android.Util.Log.Info("STPASTE", message);

    /// <summary>
    /// TOP / END keys: jump to the top or bottom of the scrollback.
    /// </summary>
    private void OnScrollRequested(bool toTop)
    {
        _webView?.EvaluateJavascript(toTop ? "termScrollTop()" : "termScrollBottom()", null);
    }

    /// <summary>
    /// Called when the CPY button on the extra keys bar is tapped. xterm.js renders
    /// to canvas so Android text selection can't reach the terminal — instead we
    /// serialize the whole scrollback (termGetBuffer in terminal.html) and put it
    /// on the clipboard.
    /// </summary>
    private void OnCopyRequested()
    {
        _webView?.EvaluateJavascript("termGetBuffer()", new CopyBufferCallback(Context));
    }

    private sealed class CopyBufferCallback : Java.Lang.Object, global::Android.Webkit.IValueCallback
    {
        private readonly Context? _context;
        public CopyBufferCallback(Context? context) { _context = context; }

        public void OnReceiveValue(Java.Lang.Object? value)
        {
            try
            {
                // EvaluateJavascript delivers the JS return value JSON-encoded.
                string? json = value?.ToString();
                if (string.IsNullOrEmpty(json) || json == "null") return;
                string text = System.Text.Json.JsonSerializer.Deserialize<string>(json) ?? "";
                if (text.Length == 0) return;
                SetClipboard(_context, text);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Copy error: {ex.Message}");
            }
        }
    }

    /// <summary>Put text on the system clipboard with a length toast.</summary>
    private static void SetClipboard(Context? context, string text)
    {
        try
        {
            if (string.IsNullOrEmpty(text)) return;
            var clipboard = (global::Android.Content.ClipboardManager?)
                context?.GetSystemService(Context.ClipboardService);
            var clip = global::Android.Content.ClipData.NewPlainText("terminal", text);
            if (clipboard != null && clip != null)
            {
                clipboard.PrimaryClip = clip;
                global::Android.Widget.Toast.MakeText(
                    context, $"Copied {text.Length} chars", global::Android.Widget.ToastLength.Short)?.Show();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"SetClipboard error: {ex.Message}");
        }
    }

    /// <summary>
    /// Strips bracketed paste delimiters from content to prevent escape injection.
    /// A malicious clipboard containing \x1b[201~ could break out of bracketed paste mode.
    /// </summary>
    private static string SanitizePasteContent(string content)
    {
        return content
            .Replace("\x1b[200~", "")
            .Replace("\x1b[201~", "");
    }

    /// <summary>
    /// Saves a clipboard image URI to the app's cache directory.
    /// Returns the file path, or null on failure.
    /// </summary>
    private string? SaveClipboardImage(global::Android.Net.Uri uri, string mimeType)
    {
        try
        {
            var context = Context;
            if (context == null) return null;

            var resolver = context.ContentResolver;
            if (resolver == null) return null;

            // Determine file extension from MIME type
            var ext = mimeType switch
            {
                "image/png" => ".png",
                "image/jpeg" or "image/jpg" => ".jpg",
                "image/gif" => ".gif",
                "image/webp" => ".webp",
                _ => ".png"
            };

            var cacheDir = context.CacheDir?.AbsolutePath;
            if (cacheDir == null) return null;

            var fileName = $"clipboard_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}{ext}";
            var filePath = System.IO.Path.Combine(cacheDir, fileName);

            using var inputStream = resolver.OpenInputStream(uri);
            if (inputStream == null) return null;

            using var outputStream = System.IO.File.Create(filePath);
            inputStream.CopyTo(outputStream);

            return filePath;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"SaveClipboardImage error: {ex.Message}");
            return null;
        }
    }

    // --- WebView → C# (URL scheme interception) ---

    /// <summary>
    /// Intercepts smartterm:// URLs from xterm.js to route events to C#.
    /// </summary>
    internal void HandleTerminalMessage(string type, string base64Data)
    {
        try
        {
            var data = Encoding.UTF8.GetString(Convert.FromBase64String(base64Data));

            switch (type)
            {
                case "input":
                    // xterm.js key event (for keys typed directly into xterm, not via
                    // our overlay) — route through OnSmartInput so sticky Ctrl/Alt from
                    // the extra keys bar apply on this path too.
                    OnSmartInput(data);
                    break;

                case "resize":
                    var parts = data.Split(',');
                    if (parts.Length == 2 &&
                        int.TryParse(parts[0], out int cols) &&
                        int.TryParse(parts[1], out int rows))
                    {
                        _termView?.RaiseSizeChanged(cols, rows);
                    }
                    break;

                case "bell":
                    // Terminal bell → vibrate
                    try
                    {
                        var vibrator = (global::Android.OS.Vibrator?)
                            Context?.GetSystemService(Context.VibratorService);
                        if (vibrator != null && vibrator.HasVibrator)
                        {
                            vibrator.Vibrate(global::Android.OS.VibrationEffect.CreateOneShot(
                                50, global::Android.OS.VibrationEffect.DefaultAmplitude));
                        }
                    }
                    catch { /* vibration not available */ }
                    break;

                case "ready":
                    var readyParts = data.Split(',');
                    if (readyParts.Length == 2 &&
                        int.TryParse(readyParts[0], out int readyCols) &&
                        int.TryParse(readyParts[1], out int readyRows))
                    {
                        _termView?.RaiseTerminalReady(readyCols, readyRows);
                        // Auto-focus to show keyboard
                        FocusTerminal();
                    }
                    break;

                // Long-press context menu + selection (terminal.html) — seam:
                // HandleMenuAction owns clipboard routing AND the select-mode
                // focus contract (see method doc).
                case "paste":
                case "copyall":
                case "copyscreen":
                case "copysel":
                case "selectmode":
                    HandleMenuAction(type, data);
                    break;

                // OSC 1339 from a shell program (terminal.html lets only known names through).
                case "appaction":
                    if (data == "storage")
                        _ = RequestStorageAccessAsync();
                    else if (data == "install")
                        _ = OpenDownloadedUpdateAsync();
                    else if (data == "wake-on")      // st-wake: a job starts (wishlist P14)
                        SmartTerminal.Platforms.Android.Services.JobWakeLock.Acquire(Context);
                    else if (data == "wake-off")     // st-wake: that job ended
                        SmartTerminal.Platforms.Android.Services.JobWakeLock.Release();
                    break;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"HandleTerminalMessage error: {ex.Message}");
        }
    }

    /// <summary>
    /// Long-press menu + selection actions from terminal.html.
    /// Owns two rules: (1) big copies (screen/all) are pulled via
    /// EvaluateJavascript, never pushed through the console bridge — multi-MB
    /// buffers would hit console-message truncation; (2) the select-mode focus
    /// contract — WebView focusability, the focus guardian's stand-down flag,
    /// and the IME hand-back MUST move together, in this one place.
    /// </summary>
    private void HandleMenuAction(string type, string data)
    {
        switch (type)
        {
            case "paste":
                // Same smart paste as the PST extra key (text or image).
                OnPasteRequested();
                break;

            case "copyall":
                _webView?.EvaluateJavascript("termGetBuffer()", new CopyBufferCallback(Context));
                break;

            case "copyscreen":
                _webView?.EvaluateJavascript("termGetScreen()", new CopyBufferCallback(Context));
                break;

            case "copysel":
                // Selection text travels in the message itself (selections are small).
                SetClipboard(Context, data);
                break;

            case "selectmode":
                // Overlay open ("1") / closed ("0"). The WebView is normally
                // non-focusable (single-IME-target fix); native text selection
                // works best when it may take focus, so allow it only while open.
                if (_webView != null)
                {
                    var on = data == "1";
                    _selectMode = on; // guardian stands down while selecting
                    _webView.Focusable = on;
                    _webView.FocusableInTouchMode = on;
                    if (!on)
                    {
                        // Overlay closed → hand the IME back to the input overlay.
                        ShowKeyboard();
                    }
                }
                break;
        }
    }

    /// <summary>
    /// File access for the shell (phone wishlist P6/P10; operator go 2026-12-12). The app targets
    /// SDK 28 and DECLARES the storage permissions, but never asked for them, so /sdcard stayed
    /// closed (Termux asks the same way, via termux-setup-storage). Shows Android's own dialog;
    /// the answer goes to files/settings/storage-access, which st-storage waits for.
    /// </summary>
    private static async Task RequestStorageAccessAsync()
    {
        string resultFile = System.IO.Path.Combine(FileSystem.AppDataDirectory, "settings", "storage-access");
        string answer;
        try
        {
            var status = await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                var read = await Permissions.RequestAsync<Permissions.StorageRead>();
                if (read != PermissionStatus.Granted) return read;
                return await Permissions.RequestAsync<Permissions.StorageWrite>();
            });
            answer = status == PermissionStatus.Granted ? "granted" : $"not granted ({status})";
        }
        catch (Exception ex)
        {
            answer = $"error: {ex.GetType().Name}: {ex.Message}";
        }
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(resultFile)!);
            System.IO.File.WriteAllText(resultFile, answer + "\n");
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Error("SmartTerminal", $"storage-access answer not written: {ex.Message} (answer was: {answer})");
        }
    }

    /// <summary>
    /// Self-update (operator go 2026-12-12): open Android's installer on the APK st-update
    /// downloaded and checked. Only this one fixed path is ever opened. The answer (or the error)
    /// goes to files/updates/install-answer for st-update to print.
    /// </summary>
    private static async Task OpenDownloadedUpdateAsync()
    {
        string dir = System.IO.Path.Combine(FileSystem.AppDataDirectory, "updates");
        string apk = System.IO.Path.Combine(dir, "SmartTerminal.apk");
        string answer;
        try
        {
            if (!System.IO.File.Exists(apk))
                answer = "error: no downloaded update at files/updates/SmartTerminal.apk";
            else
            {
                await MainThread.InvokeOnMainThreadAsync(() => Launcher.Default.OpenAsync(
                    new OpenFileRequest("Install SmartTerminal update",
                        new ReadOnlyFile(apk, "application/vnd.android.package-archive"))));
                answer = "installer opened";
            }
        }
        catch (Exception ex)
        {
            answer = $"error: {ex.GetType().Name}: {ex.Message}";
        }
        try { System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "install-answer"), answer + "\n"); }
        catch (Exception ex) { global::Android.Util.Log.Error("SmartTerminal", $"install answer not written: {ex.Message} ({answer})"); }
    }

    // --- WebViewClient ---

    /// <summary>
    /// Prevents the WebView from navigating away from terminal.html.
    /// </summary>
    private class TerminalWebViewClient : WebViewClient
    {
        public override bool ShouldOverrideUrlLoading(WebView? view, IWebResourceRequest? request)
            => true; // block all page-initiated navigation
    }

    /// <summary>
    /// Intercepts console.log messages from terminal.html for JS → C# communication.
    /// Messages prefixed with "smartterm:" are parsed and routed to HandleTerminalMessage.
    /// This replaces the unreliable window.location URL scheme interception.
    /// </summary>
    private class TerminalChromeClient : WebChromeClient
    {
        private readonly SmartTerminalHandler _handler;

        public TerminalChromeClient(SmartTerminalHandler handler) => _handler = handler;

        public override bool OnConsoleMessage(ConsoleMessage? consoleMessage)
        {
            var msg = consoleMessage?.Message();
            if (msg != null && msg.StartsWith("smartterm:"))
            {
                // Parse: smartterm:type:base64data
                var prefixLen = "smartterm:".Length;
                var secondColon = msg.IndexOf(':', prefixLen);
                if (secondColon > prefixLen)
                {
                    var type = msg.Substring(prefixLen, secondColon - prefixLen);
                    var data = msg.Substring(secondColon + 1);
                    _handler.HandleTerminalMessage(type, data);
                }
                return true;
            }
            return base.OnConsoleMessage(consoleMessage);
        }
    }
}

// ==========================================================
// SmartInputEditText — The SwiftKey fix.
//
// This invisible EditText overrides onCreateInputConnection to
// return our custom InputConnection that catches commitText().
// ==========================================================

internal class SmartInputEditText : EditText
{
    private readonly Action<string> _onInput;

    /// <summary>Raised from OnWindowFocusChanged — lets the handler retry a
    /// deferred keyboard-show once the Activity window actually has focus
    /// (the cold-start "ready fires too early" case).</summary>
    public event Action<bool>? WindowFocusChanged;

    public SmartInputEditText(Context context, Action<string> onInput)
        : base(context)
    {
        _onInput = onInput;

        // Make it capture keyboard but not display anything
        ImeOptions = ImeAction.None;
        SetRawInputType(KeyboardInputType());
        Focusable = true;
        FocusableInTouchMode = true;
    }

    /// <summary>
    /// Regain focus + keyboard on every window-focus gain (launch, return from
    /// another app) — without this the operator must tap the terminal once or
    /// twice before typing. MERGED 2026-07-28 from two independent fixes of the
    /// same bug: this trigger (every gain, f00c39e) + the handler's robust show
    /// path (WindowInsetsController on API 30+, where ShowSoftInput(Implicit)
    /// can be a no-op). The handler subscribes via the event and does the show.
    /// </summary>
    public override void OnWindowFocusChanged(bool hasWindowFocus)
    {
        base.OnWindowFocusChanged(hasWindowFocus);
        WindowFocusChanged?.Invoke(hasWindowFocus);
    }

    /// <summary>
    /// What the field tells the keyboard. Default: text with autocorrect (your own keyboard, all its
    /// functions). With `stsettings autocorrect off` (file files/settings/no-autocorrect; wishlist P17,
    /// 2026-12-11: autocorrect mangled five short messages in one evening, one readable as a go):
    /// no suggestions, plus the visible-password variation, because many keyboards ignore the
    /// no-suggestions flag alone. Cost: on many keyboards that also switches off swipe typing,
    /// which is why it is a switch and off by default. Read at every keyboard attach, so it takes
    /// effect the next time the keyboard opens.
    /// </summary>
    internal static InputTypes KeyboardInputType()
    {
        bool noAutocorrect = false;
        try { noAutocorrect = System.IO.File.Exists(System.IO.Path.Combine(FileSystem.AppDataDirectory, "settings", "no-autocorrect")); }
        catch { /* unreadable settings: keep the default, the keyboard as the user knows it */ }
        return noAutocorrect
            ? InputTypes.ClassText | InputTypes.TextFlagNoSuggestions | InputTypes.TextVariationVisiblePassword
            : InputTypes.ClassText | InputTypes.TextFlagAutoCorrect;
    }

    public override IInputConnection OnCreateInputConnection(EditorInfo? outAttrs)
    {
        if (outAttrs != null)
        {
            outAttrs.InputType = KeyboardInputType();   // re-read on every keyboard attach
            outAttrs.ImeOptions = (ImeFlags)((int)ImeAction.None | 0x2000000);

            // Tell the keyboard where the cursor is and what stands before it, at attach
            // time. Its later questions often arrive on a connection Android has already
            // replaced ("getExtractedText on inactive InputConnection"), and a keyboard
            // that believes the field is empty treats every space as a sentence start.
            var fieldText = Reconciler.FieldText;
            outAttrs.InitialSelStart = fieldText.Length;
            outAttrs.InitialSelEnd = fieldText.Length;
            if (global::Android.OS.Build.VERSION.SdkInt >= global::Android.OS.BuildVersionCodes.R)
                outAttrs.SetInitialSurroundingText(new Java.Lang.String(fieldText));
        }
        Reconciler.ConnectionRestarted();
        return new SmartInputConnection(this, true, _tracedInput!, Reconciler);
    }

    // ONE reconciler for the life of this view. Android re-creates the input connection
    // several times a minute; a reconciler per connection forgot everything each time
    // (trace 2026-12-02: record=[model] became record=[] at a restart).
    private SmartTerminal.Input.ImeTextReconciler? _reconciler;
    private Action<string>? _tracedInput;

    private SmartTerminal.Input.ImeTextReconciler Reconciler
    {
        get
        {
            if (_reconciler == null)
            {
#if DEBUG
                // Trace what is actually SENT to the shell, so a trace shows calls and effect together.
                _tracedInput = sent =>
                {
                    global::Android.Util.Log.Debug("STIME", $"  -> sent [{sent.Replace("\x7f", "<BS>").Replace("\r", "<CR>")}]");
                    _onInput(sent);
                };
#else
                _tracedInput = _onInput;
#endif
                _reconciler = new SmartTerminal.Input.ImeTextReconciler(_tracedInput);
            }
            return _reconciler;
        }
    }

    /// <summary>
    /// Physical/Bluetooth keyboards (and some IMEs) dispatch key events to the
    /// view directly, bypassing InputConnection.SendKeyEvent — without this
    /// override, Ctrl chords from a real keyboard land in the EditText buffer
    /// and never reach the terminal.
    /// </summary>
    public override bool OnKeyDown(Keycode keyCode, KeyEvent? e)
    {
        if (SmartInputConnection.TranslateKeyEvent(e, _onInput))
            return true;
        return base.OnKeyDown(keyCode, e);
    }
}

// ==========================================================
// SmartInputConnection — The actual commitText() interceptor.
//
// Standard terminals only handle sendKeyEvent() — they miss
// SwiftKey/Gboard predictions which arrive via commitText().
// We catch both and forward everything.
// ==========================================================

internal class SmartInputConnection : BaseInputConnection
{
    private readonly Action<string> _onInput;

    // All the text logic (which characters to send, which to hold, which are repeats)
    // lives in ImeTextReconciler, which has no Android types and is replayed against
    // recorded keyboard traces in tools/tests/ImeReplay. This class only translates
    // Android's callbacks into it. Change the rules there, and add the trace as a test.
    private readonly SmartTerminal.Input.ImeTextReconciler _reconciler;

    public SmartInputConnection(global::Android.Views.View targetView, bool fullEditor, Action<string> onInput,
        SmartTerminal.Input.ImeTextReconciler reconciler)
        : base(targetView, fullEditor)
    {
        // Both are owned by the view and outlive this connection.
        _onInput = onInput;
        _reconciler = reconciler;
    }

    // Trace of what the keyboard actually calls, in order (logcat tag STIME, Debug builds only):
    //   adb logcat -s STIME:D
    // Keyboard fixes here used to be written against an ASSUMED call sequence; this prints
    // the real one, in the form the replay test takes.
    [System.Diagnostics.Conditional("DEBUG")]
    private void ImeTrace(string call, string? text)
    {
        global::Android.Util.Log.Debug("STIME", $"{call} text=[{text}] {_reconciler.Describe()}");
    }

    /// <summary>
    /// SwiftKey, Gboard, and other predictive keyboards send completed words here.
    /// Standard terminals DROP this. We don't.
    /// </summary>
    public override bool CommitText(Java.Lang.ICharSequence? text, int newCursorPosition)
    {
        var committed = text?.ToString() ?? "";
        ImeTrace("commitText", committed);
        _reconciler.CommitText(committed);
        return true;
    }

    public override bool FinishComposingText()
    {
        ImeTrace("finishComposingText", null);
        _reconciler.FinishComposingText();
        return base.FinishComposingText();
    }

    /// <summary>
    /// Physical keyboards and some apps send individual key events here.
    /// </summary>
    public override bool SendKeyEvent(KeyEvent? e)
    {
        if (e?.Action == KeyEventActions.Down)
        {
            ImeTrace("sendKeyEvent", e.KeyCode.ToString());
            if (e.KeyCode == Keycode.Enter || e.KeyCode == Keycode.Tab)
                _reconciler.NoteLineKey();
            if (e.KeyCode == Keycode.Del)
            {
                // Through the reconciler, so the field it reports loses the character too.
                _reconciler.BackspaceKey();
                return true;
            }
        }
        else if (e?.Action == KeyEventActions.Up && e.KeyCode == Keycode.Del)
        {
            return true;
        }
        if (TranslateKeyEvent(e, _onInput))
            return true;
        return base.SendKeyEvent(e);
    }

    /// <summary>
    /// Shared key-event → terminal-bytes translation, used by both the
    /// InputConnection path (SendKeyEvent) and the view path (OnKeyDown).
    /// Returns true if the event was consumed.
    /// </summary>
    internal static bool TranslateKeyEvent(KeyEvent? e, Action<string> onInput)
    {
        if (e?.Action != KeyEventActions.Down)
            return false;

        switch (e.KeyCode)
        {
            case Keycode.Enter:
                onInput("\r");
                return true;

            case Keycode.Del:
                onInput("\x7f"); // DEL
                return true;

            case Keycode.Tab:
                onInput("\t");
                return true;

            case Keycode.Escape:
                onInput("\x1b");
                return true;

            // Arrow keys → ANSI escape sequences
            case Keycode.DpadUp:
                onInput("\x1b[A");
                return true;

            case Keycode.DpadDown:
                onInput("\x1b[B");
                return true;

            case Keycode.DpadRight:
                onInput("\x1b[C");
                return true;

            case Keycode.DpadLeft:
                onInput("\x1b[D");
                return true;

            default:
                // With Ctrl held, GetUnicodeChar() returns 0 on many devices —
                // derive the letter from the keycode so Ctrl-C still maps to 0x03.
                if (e.IsCtrlPressed && e.KeyCode >= Keycode.A && e.KeyCode <= Keycode.Z)
                {
                    onInput(((char)(e.KeyCode - Keycode.A + 1)).ToString());
                    return true;
                }

                // Regular character from physical keyboard
                var ch = (char)e.UnicodeChar;
                if (ch != 0)
                {
                    // Ctrl+letter → control byte (Ctrl-C = 0x03), for keyboards
                    // that send a real Ctrl chord
                    if (e.IsCtrlPressed)
                    {
                        var lower = char.ToLower(ch);
                        if (lower >= 'a' && lower <= 'z')
                        {
                            onInput(((char)(lower - 'a' + 1)).ToString());
                            return true;
                        }
                    }
                    onInput(ch.ToString());
                    return true;
                }
                break;
        }

        return false;
    }

    /// <summary>
    /// Composing text (mid-prediction) — emitted live, character by character.
    /// </summary>
    public override bool SetComposingText(Java.Lang.ICharSequence? text, int newCursorPosition)
    {
        var composing = text?.ToString() ?? "";
        ImeTrace("setComposingText", composing);
        _reconciler.SetComposingText(composing);
        return true;
    }

    public override bool SetComposingRegion(int start, int end)
    {
        ImeTrace("setComposingRegion", start + ".." + end);
        _reconciler.SetComposingRegion(start, end);
        return true;
    }

    public override bool DeleteSurroundingText(int beforeLength, int afterLength)
    {
        ImeTrace("deleteSurroundingText", beforeLength + "/" + afterLength);
        _reconciler.DeleteSurroundingText(beforeLength);
        return true;
    }

    // --- Answering the keyboard's questions about the field -------------------------
    //
    // A predictive keyboard asks "what text do you hold, and where is the cursor?" when
    // it attaches. BaseInputConnection answers that with null. SwiftKey then logs
    // "could not obtain extracted text / onStartInput event aborted" (read off the phone
    // 2026-12-02) and drops to a letter-by-letter mode with no prediction bar and no
    // swipe. So answer, and answer consistently everywhere: the field holds the text
    // that was recently delivered to the shell, with the cursor at its end.

    public override ExtractedText? GetExtractedText(ExtractedTextRequest? request, GetTextFlags flags)
    {
        var fieldText = _reconciler.FieldText;
        return new ExtractedText
        {
            Text = new Java.Lang.String(fieldText),
            StartOffset = 0,
            PartialStartOffset = -1,
            PartialEndOffset = -1,
            SelectionStart = fieldText.Length,
            SelectionEnd = fieldText.Length,
            Flags = 0,
        };
    }

    public override Java.Lang.ICharSequence? GetTextBeforeCursorFormatted(int length, GetTextFlags flags)
    {
        var fieldText = _reconciler.FieldText;
        var visible = fieldText.Length > length ? fieldText.Substring(fieldText.Length - length) : fieldText;
        return new Java.Lang.String(visible);
    }

    public override Java.Lang.ICharSequence? GetTextAfterCursorFormatted(int length, GetTextFlags flags)
        => new Java.Lang.String("");

    public override Java.Lang.ICharSequence? GetSelectedTextFormatted(GetTextFlags flags)
        => null;
}
#endif
