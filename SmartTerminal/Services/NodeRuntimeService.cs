using System.Diagnostics;
using System.IO.Compression;

namespace SmartTerminal.Services;

/// <summary>
/// Wires the bundled Node.js runtime (repackaged Termux build, shipped as lib*.so
/// beside libpty.so) into the shell environment.
///
/// Android constraints this dance satisfies (see ROADMAP "Load-bearing platform constraints"):
///  - Binaries can only exec from nativeLibraryDir, and only lib*.so names get there,
///    so node ships as libnode.so.
///  - The ELF wants versioned sonames (libz.so.1, libcrypto.so.3, ...) which are not
///    APK-legal names, so first-run symlinks in filesDir/lib provide them. The symlink
///    TARGETS live in exec/load-allowed nativeLibraryDir, which satisfies SELinux.
///  - nativeLibraryDir is read-only, so HOME/TMPDIR/npm caches point at filesDir.
///
/// Call Setup() once at startup, BEFORE any PTY spawns. pty.c preserves HOME/PATH
/// when already set, so Os.Setenv here flows into every shell.
/// </summary>
public static class NodeRuntimeService
{
    private const string Tag = "SmartTerminal.Node";

    /// <summary>Versioned soname -> canonical APK lib name.</summary>
    private static readonly (string Link, string Target)[] SonameLinks =
    {
        ("libz.so.1",         "libz.so"),
        ("libcrypto.so.3",    "libcrypto.so"),
        ("libssl.so.3",       "libssl.so"),
        ("libsqlite3.so.0",   "libsqlite3.so"),
        ("libicudata.so.78",  "libicudata.so"),
        ("libicui18n.so.78",  "libicui18n.so"),
        ("libicuuc.so.78",    "libicuuc.so"),
        // Termux moved to ICU 79 (seen 2026-12-02: node failed its self-test with
        // "libicui18n.so.79 not found"). The number follows whatever fetch-node-libs.sh
        // downloaded that day; both generations are linked so either payload starts.
        ("libicudata.so.79",  "libicudata.so"),
        ("libicui18n.so.79",  "libicui18n.so"),
        ("libicuuc.so.79",    "libicuuc.so"),
        // bash (Native/bash/fetch-bash.sh). Its own NEEDED list is
        // libandroid-support.so, libreadline.so.8, libiconv.so, libdl.so, libc.so;
        // only the versioned two need a link, and libdl/libc come from bionic.
        // libncursesw.so.6 is pulled in transitively by readline.
        ("libreadline.so.8",  "libreadline.so"),
        ("libncursesw.so.6",  "libncursesw.so"),
    };

    public static bool NodeAvailable { get; private set; }

    public static void Setup()
    {
#if ANDROID
        try
        {
            var ctx = Android.App.Application.Context;
            string nativeDir = ctx.ApplicationInfo!.NativeLibraryDir!;
            string filesDir = ctx.FilesDir!.AbsolutePath;

            if (!File.Exists(Path.Combine(nativeDir, "libnode.so")))
            {
                Android.Util.Log.Info(Tag, "libnode.so not bundled — node runtime disabled.");
                NodeAvailable = false;
                return;
            }

            string binDir = Path.Combine(filesDir, "bin");
            string libDir = Path.Combine(filesDir, "lib");
            string homeDir = Path.Combine(filesDir, "home");
            string tmpDir = Path.Combine(filesDir, "tmp");
            foreach (var d in new[] { binDir, libDir, homeDir, tmpDir })
                Directory.CreateDirectory(d);

            // The $BROWSER opener signals us via tmp/open-url — it cannot start
            // activities itself (am's binder call is denied for untrusted_app), but
            // this app process may. Watch for the whole app lifetime.
            StartOpenUrlWatcher(tmpDir);

            // bin/node -> nativeLibraryDir/libnode.so (argv[0] must be "node", not "libnode.so")
            EnsureSymlink(Path.Combine(binDir, "node"), Path.Combine(nativeDir, "libnode.so"));

            // Versioned sonames the ELF headers reference.
            foreach (var (link, target) in SonameLinks)
                EnsureSymlink(Path.Combine(libDir, link), Path.Combine(nativeDir, target));

            // bin/bash -> libbash.so (Termux BIONIC build; the old static-musl bash died
            // with SIGSYS on every pipeline because musl's stat/access go through the
            // seccomp-blocked statx/faccessat2 — see fetch-bash.sh). Claude Code's shell
            // detection (cli.js NzY) requires a shell whose PATH STRING contains
            // "bash"/"zsh" — mksh can never qualify — and probes `which bash` + $SHELL.
            // The symlink satisfies both; SHELL is set below. pty.c takes its shell as an
            // explicit parameter, so the terminal itself stays mksh.
            //
            // bash loads libreadline/libncursesw/libiconv/libandroid-support out of
            // LD_LIBRARY_PATH (set below). Its ELF carries a Termux DT_RUNPATH we cannot
            // reach, but that is harmless and needs no patchelf: RUNPATH (unlike the older
            // RPATH) is searched AFTER LD_LIBRARY_PATH, so our dirs win. Device-verified.
            string bashLib = Path.Combine(nativeDir, "libbash.so");
            bool bashPresent = File.Exists(bashLib);
            string bashBin = Path.Combine(binDir, "bash");
            if (bashPresent)
                EnsureSymlink(bashBin, bashLib);

            // bin/rg -> librg.so (static musl ripgrep). Claude Code's alias sets
            // USE_BUILTIN_RIPGREP=0 (vendored rg can't exec from filesDir), so its
            // search tools resolve rg from PATH — this symlink.
            string rgLib = Path.Combine(nativeDir, "librg.so");
            bool rgPresent = File.Exists(rgLib);
            if (rgPresent)
                EnsureSymlink(Path.Combine(binDir, "rg"), rgLib);

            // Environment for every child the PTY forks (pty.c preserves pre-set HOME/PATH).
            // Set BOTH environs: Os.Setenv hits the native environ (inherited by forkpty
            // children); Environment.SetEnvironmentVariable hits the managed snapshot
            // (used by System.Diagnostics.Process children). They do not sync themselves.
            string path = Android.Systems.Os.Getenv("PATH") ?? "/system/bin";
            var env = new Dictionary<string, string>
            {
                ["PATH"] = $"{binDir}:{path}",
                ["LD_LIBRARY_PATH"] = $"{nativeDir}:{libDir}",
                ["HOME"] = homeDir,
                ["TMPDIR"] = tmpDir,
                // The bundled Node is a repackaged Termux build with a compiled-in
                // OPENSSL_CONF default of /data/data/com.termux/.../openssl.cnf. When the
                // Termux app is installed, that path is another app's private 0700 dir, so
                // opening it returns EACCES — which OpenSSL 3 treats as FATAL (an *absent*
                // file, ENOENT, it tolerates; a *forbidden* one it does not). Any TLS init
                // (claude's cli.js, stpkg's https downloader) then dies with exit 13. Point
                // OPENSSL_CONF at an always-readable empty config so OpenSSL uses built-in
                // defaults; Node's CA trust store is compiled in, so TLS is unaffected.
                ["OPENSSL_CONF"] = "/dev/null",
            };
            if (bashPresent)
                env["SHELL"] = bashBin;
            foreach (var (k, v) in env)
            {
                Android.Systems.Os.Setenv(k, v, true);
                Environment.SetEnvironmentVariable(k, v);
            }

            if (bashPresent)
                ToolSelfTest("bash", bashBin, "-c \"echo $BASH_VERSION\"");
            if (rgPresent)
                ToolSelfTest("rg", Path.Combine(binDir, "rg"), "--version");
            if (bashPresent)
                RuntimeExecSelfTest(bashLib, tmpDir);

            NodeAvailable = SelfTest(Path.Combine(binDir, "node"));
            if (NodeAvailable)
                ExportTrustedCertificates(Path.Combine(binDir, "node"), filesDir);

            SetupClaude(filesDir, homeDir, nativeDir);
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error(Tag, $"Node runtime setup failed: {ex}");
            NodeAvailable = false;
        }
#endif
    }

    public static bool ClaudeAvailable { get; private set; }

#if ANDROID
    /// <summary>
    /// Claude Code 2.1.112 — the last PURE-JAVASCRIPT release (2.1.113+ became a thin
    /// wrapper around a compiled musl binary). Running cli.js on the bundled BIONIC Node
    /// means DNS resolves via Android's netd — musl cannot (no /etc/resolv.conf on
    /// Android) — and bionic Node is seccomp-allowlisted, so no SIGSYS shim is needed.
    /// cli.js ships as a MauiAsset (claude-js.zip), extracted to filesDir on first run.
    /// (The musl-binary + shim path is the documented fallback; see ROADMAP 2026-07-05.)
    /// </summary>
    private static void SetupClaude(string filesDir, string homeDir, string nativeDir)
    {
        if (!NodeAvailable)
        {
            Android.Util.Log.Info(Tag, "node unavailable — claude-js disabled.");
            ClaudeAvailable = false;
            return;
        }

        string nodePath = Path.Combine(filesDir, "bin", "node");
        string jsDir = Path.Combine(filesDir, "claude-js");
        string cliJs = Path.Combine(jsDir, "cli.js");

        if (!File.Exists(cliJs) && !ExtractClaudeJs(jsDir))
        {
            ClaudeAvailable = false;
            return;
        }

        // BROWSER opener: claude's cli.js opens the OAuth login via `$BROWSER <url>`, else
        // xdg-open (absent on Android -> "Browser didn't open"). Point it at our native opener
        // (in nativeLibraryDir, exec-allowed), which hands the URL to `am start` -> system
        // browser. Kills the copy-paste-the-login-link problem. Only set if the lib is present.
        string opener = Path.Combine(nativeDir, "libbrowseropener.so");
        string browserEnv = File.Exists(opener) ? $"BROWSER={opener} " : "";

        string rc = Path.Combine(homeDir, ".mkshrc");
        // Start in HOME (app cwd "/" is unlistable for untrusted_app). USE_BUILTIN_RIPGREP=0:
        // the vendored rg can't exec from filesDir (SELinux W^X) — search resolves to the
        // bundled bin/rg from PATH instead. DISABLE_AUTOUPDATER=1: 2.1.112 is the last
        // pure-JS release; an auto-update would swap in the native musl binary, which
        // cannot resolve DNS on Android (no /etc/resolv.conf) — the updater must never run.
        // claude = node cli.js on the bionic runtime.
        string rcBody = $"cd \"$HOME\"\nalias claude='USE_BUILTIN_RIPGREP=0 DISABLE_AUTOUPDATER=1 {browserEnv}{nodePath} {cliJs}'\n";
        if (!File.Exists(rc) || File.ReadAllText(rc) != rcBody)
            File.WriteAllText(rc, rcBody);
        Android.Systems.Os.Setenv("ENV", rc, true);
        Environment.SetEnvironmentVariable("ENV", rc);

        ClaudeAvailable = ClaudeSelfTest(nodePath, cliJs);
    }

    private static bool ExtractClaudeJs(string jsDir)
    {
        try
        {
            Directory.CreateDirectory(jsDir);
            using var asset = Microsoft.Maui.Storage.FileSystem
                .OpenAppPackageFileAsync("claude-js.zip").GetAwaiter().GetResult();
            using var zip = new ZipArchive(asset, ZipArchiveMode.Read);
            zip.ExtractToDirectory(jsDir, overwriteFiles: true);
            Android.Util.Log.Info(Tag, "claude-js extracted.");
            return true;
        }
        catch (FileNotFoundException)
        {
            Android.Util.Log.Info(Tag, "claude-js.zip not bundled — claude disabled.");
            return false;
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error(Tag, $"claude-js extract failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Writes Node's own built-in certificate authorities to files/etc/cacert.pem and
    /// points NODE_EXTRA_CA_CERTS and SSL_CERT_FILE at it.
    ///
    /// Why: with the Termux Node 26.13.1 payload every TLS connection failed with
    /// UNABLE_TO_GET_ISSUER_CERT_LOCALLY (probed on the device against four hosts, all
    /// presenting their genuine chains), although tls.rootCertificates listed 118
    /// authorities. The Node 26.3.1 payload this app was first built around verified
    /// against that list by itself. Why the newer build does not is not established;
    /// handing it the same list as a file works whichever store it consults.
    /// </summary>
    private static void ExportTrustedCertificates(string nodePath, string filesDir)
    {
        try
        {
            string etcDir = Path.Combine(filesDir, "etc");
            Directory.CreateDirectory(etcDir);
            string bundlePath = Path.Combine(etcDir, "cacert.pem");

            var psi = new ProcessStartInfo
            {
                FileName = nodePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("require('fs').writeFileSync(process.argv[1], require('tls').rootCertificates.join('\\n') + '\\n'); console.log(require('tls').rootCertificates.length)");
            psi.ArgumentList.Add(bundlePath);
            psi.EnvironmentVariables["LD_LIBRARY_PATH"] = Android.Systems.Os.Getenv("LD_LIBRARY_PATH") ?? "";
            psi.EnvironmentVariables["OPENSSL_CONF"] = "/dev/null";
            using var process = Process.Start(psi)!;
            string certificateCount = process.StandardOutput.ReadToEnd().Trim();
            string errorText = process.StandardError.ReadToEnd().Trim();
            process.WaitForExit(30_000);

            if (process.ExitCode != 0 || !File.Exists(bundlePath) || new FileInfo(bundlePath).Length == 0)
            {
                Android.Util.Log.Error(Tag, $"certificate export FAILED: exit={process.ExitCode} err='{errorText}' — TLS will likely fail");
                return;
            }

            foreach (var name in new[] { "NODE_EXTRA_CA_CERTS", "SSL_CERT_FILE" })
            {
                Android.Systems.Os.Setenv(name, bundlePath, true);
                Environment.SetEnvironmentVariable(name, bundlePath);
            }
            Android.Util.Log.Info(Tag, $"certificate export OK: {certificateCount} authorities -> {bundlePath}");
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error(Tag, $"certificate export EXCEPTION: {ex.Message} — TLS will likely fail");
        }
    }

    private static bool ClaudeSelfTest(string nodePath, string cliJs)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = nodePath,
                Arguments = $"{cliJs} --version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.EnvironmentVariables["HOME"] = Android.Systems.Os.Getenv("HOME") ?? "";
            psi.EnvironmentVariables["TMPDIR"] = Android.Systems.Os.Getenv("TMPDIR") ?? "";
            psi.EnvironmentVariables["LD_LIBRARY_PATH"] = Android.Systems.Os.Getenv("LD_LIBRARY_PATH") ?? "";
            psi.EnvironmentVariables["USE_BUILTIN_RIPGREP"] = "0";
            using var p = Process.Start(psi)!;
            string stdout = p.StandardOutput.ReadToEnd().Trim();
            string stderr = p.StandardError.ReadToEnd().Trim();
            p.WaitForExit(60_000);

            if (p.ExitCode == 0 && stdout.Length > 0)
            {
                Android.Util.Log.Info(Tag, $"claude self-test OK: {stdout}");
                return true;
            }
            Android.Util.Log.Error(Tag, $"claude self-test FAILED: exit={p.ExitCode} out='{stdout}' err='{stderr}'");
            return false;
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error(Tag, $"claude self-test EXCEPTION: {ex.Message}");
            return false;
        }
    }
#endif

#if ANDROID
    // Kept alive for the app lifetime — a GC'd FileObserver stops watching silently.
    private static OpenUrlObserver? _openUrlObserver;

    private static void StartOpenUrlWatcher(string tmpDir)
    {
        _openUrlObserver = new OpenUrlObserver(tmpDir);
        _openUrlObserver.StartWatching();
        Android.Util.Log.Info(Tag, $"open-url watcher armed on {tmpDir}");
    }

    /// <summary>
    /// Watches tmp/ for "open-url", written by libbrowseropener.so when claude's
    /// OAuth login runs `$BROWSER url`. The opener execs no am (denied for
    /// untrusted_app on real devices — ROADMAP 2026-07-07); it writes the URL
    /// atomically (tmp + rename) and this observer opens it from the app process,
    /// which is allowed to start activities.
    /// </summary>
    private sealed class OpenUrlObserver : Android.OS.FileObserver
    {
        private readonly string _dir;

        public OpenUrlObserver(string dir)
#pragma warning disable CS0618, CA1422 // string ctor deprecated in API 29; the File ctor needs 29+, minSdk is 26
            : base(dir, Android.OS.FileObserverEvents.MovedTo | Android.OS.FileObserverEvents.CloseWrite)
#pragma warning restore CS0618, CA1422
        {
            _dir = dir;
        }

        public override void OnEvent(Android.OS.FileObserverEvents e, string? path)
        {
            if (path != "open-url") return;
            string file = Path.Combine(_dir, "open-url");
            try
            {
                string url = File.ReadAllText(file).Trim();
                File.Delete(file);
                if (!url.StartsWith("http://") && !url.StartsWith("https://"))
                {
                    Android.Util.Log.Warn(Tag, $"open-url ignored (non-http scheme): '{url}'");
                    return;
                }
                Android.Util.Log.Info(Tag, $"open-url -> browser: {url}");
                Microsoft.Maui.ApplicationModel.MainThread.BeginInvokeOnMainThread(async () =>
                {
                    try { await Microsoft.Maui.ApplicationModel.Browser.Default.OpenAsync(url); }
                    catch (Exception ex) { Android.Util.Log.Error(Tag, $"Browser.OpenAsync failed: {ex.Message}"); }
                });
            }
            catch (FileNotFoundException) { /* raced a duplicate event for the same file */ }
            catch (Exception ex)
            {
                Android.Util.Log.Error(Tag, $"open-url handling failed: {ex.Message}");
            }
        }
    }

    private static void EnsureSymlink(string link, string target)
    {
        try { Android.Systems.Os.Remove(link); } catch { /* didn't exist */ }
        Android.Systems.Os.Symlink(target, link);
    }

    /// <summary>
    /// Can this app execute a binary from ITS OWN writable storage? Android's
    /// SELinux W^X forbids that for apps targeting SDK >= 29 — targetSdkVersion
    /// is pinned to 28 (AndroidManifest) precisely to allow it, because runtime
    /// package installs (stpkg: git, python, ...) depend on it. This test copies
    /// a known-good static binary into tmp, chmods it, runs it, and logs the
    /// verdict. stpkg should check this log line's outcome before promising installs.
    /// </summary>
    private static void RuntimeExecSelfTest(string knownGoodBinary, string tmpDir)
    {
        string probe = Path.Combine(tmpDir, "rtexec-probe");
        try
        {
            File.Copy(knownGoodBinary, probe, overwrite: true);
            Android.Systems.Os.Chmod(probe, 0x1C0 /* 0700 */);
            var psi = new ProcessStartInfo
            {
                FileName = probe,
                Arguments = "-c \"echo rtexec-ok\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var p = Process.Start(psi)!;
            string stdout = p.StandardOutput.ReadToEnd().Trim();
            p.StandardError.ReadToEnd();
            p.WaitForExit(10_000);
            if (p.ExitCode == 0 && stdout == "rtexec-ok")
                Android.Util.Log.Info(Tag, "runtime-exec self-test OK: app storage is executable (targetSdk<=28 in effect) — stpkg installs possible");
            else
                Android.Util.Log.Error(Tag, $"runtime-exec self-test BLOCKED: exit={p.ExitCode} out='{stdout}' — W^X still enforced, stpkg installs impossible");
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error(Tag, $"runtime-exec self-test BLOCKED (exception): {ex.Message}");
        }
        finally
        {
            try { File.Delete(probe); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Spawn a bundled tool in the app domain and log its version line. The static
    /// musl binaries (bash, rg) can't take the sigsys LD_PRELOAD shim, so this log
    /// line is the proof that Android's untrusted_app seccomp tolerates them on
    /// this device (exit 159 = SIGSYS if not).
    /// </summary>
    private static void ToolSelfTest(string label, string path, string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = path,
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var p = Process.Start(psi)!;
            string stdout = p.StandardOutput.ReadToEnd().Trim();
            string stderr = p.StandardError.ReadToEnd().Trim();
            p.WaitForExit(10_000);
            if (p.ExitCode == 0 && stdout.Length > 0)
                Android.Util.Log.Info(Tag, $"{label} self-test OK: {stdout.Split('\n')[0]}");
            else
                Android.Util.Log.Error(Tag, $"{label} self-test FAILED: exit={p.ExitCode} out='{stdout}' err='{stderr}'");
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error(Tag, $"{label} self-test EXCEPTION: {ex.Message}");
        }
    }

    /// <summary>
    /// Spawn `node --version` directly (same untrusted_app domain as PTY children)
    /// and log the outcome — the mechanical proof the runtime works on this device.
    /// </summary>
    private static bool SelfTest(string nodePath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = nodePath,
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            // Belt and braces: the managed env snapshot can lag native setenv.
            psi.EnvironmentVariables["LD_LIBRARY_PATH"] = Android.Systems.Os.Getenv("LD_LIBRARY_PATH") ?? "";
            psi.EnvironmentVariables["HOME"] = Android.Systems.Os.Getenv("HOME") ?? "";
            psi.EnvironmentVariables["TMPDIR"] = Android.Systems.Os.Getenv("TMPDIR") ?? "";
            using var p = Process.Start(psi)!;
            string stdout = p.StandardOutput.ReadToEnd().Trim();
            string stderr = p.StandardError.ReadToEnd().Trim();
            p.WaitForExit(10_000);

            if (p.ExitCode == 0 && stdout.StartsWith('v'))
            {
                Android.Util.Log.Info(Tag, $"node self-test OK: {stdout}");
                return true;
            }
            Android.Util.Log.Error(Tag, $"node self-test FAILED: exit={p.ExitCode} out='{stdout}' err='{stderr}'");
            return false;
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error(Tag, $"node self-test EXCEPTION: {ex.Message}");
            return false;
        }
    }
#endif
}
