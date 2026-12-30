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

    /// <summary>Holds what the terminal should say once about helper files an update left alone.</summary>
    public static PhoneHomeFiles? HelperFiles { get; private set; }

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

            // Native git (Termux bionic build, fetched by Native/git/fetch-git.sh).
            // Recipe measured on the device by the phone-claude session, ROADMAP "Route 2c":
            //  - git starts its helpers BY NAME from GIT_EXEC_PATH, and that folder must
            //    contain `git` itself, or `git remote-https` resolves to some other git on
            //    PATH and an https clone dies blaming the remote helper.
            //  - the stock libexec/git-core is ~150 links to one binary; we create only the
            //    three that are separate programs or needed by name. Builtins (status, diff,
            //    log, commit, ...) run inside the git binary and need no link.
            string gitLib = Path.Combine(nativeDir, "libgit.so");
            string gitRemoteLib = Path.Combine(nativeDir, "libgitremotehttp.so");
            bool gitPresent = File.Exists(gitLib) && File.Exists(gitRemoteLib);
            string gitExecDir = Path.Combine(filesDir, "libexec", "git-core");
            string gitTemplateDir = Path.Combine(filesDir, "share", "git-templates");
            if (gitPresent)
            {
                Directory.CreateDirectory(gitExecDir);
                Directory.CreateDirectory(gitTemplateDir);
                EnsureSymlink(Path.Combine(binDir, "git"), gitLib);
                EnsureSymlink(Path.Combine(gitExecDir, "git"), gitLib);
                foreach (var transport in new[] { "git-remote-http", "git-remote-https", "git-remote-ftp", "git-remote-ftps" })
                    EnsureSymlink(Path.Combine(gitExecDir, transport), gitRemoteLib);

                // All helper names that are really `git` itself (git-upload-pack, git-receive-pack,
                // ... 146 in git 2.56). git starts them by name; with only `git` linked, every LOCAL
                // clone failed with "git-upload-pack: inaccessible or not found" (device 2026-12-03).
                // The list comes from the Termux package, written by Native/git/fetch-git.sh.
                int linked = 0;
                using (var list = OpenAssetOrNull("git/git-core-links.txt"))
                {
                    if (list == null)
                    {
                        Android.Util.Log.Error(Tag, "git-core: helper list not bundled -- local clone/push will fail");
                    }
                    else
                    {
                        using var reader = new StreamReader(list);
                        string? name;
                        while ((name = reader.ReadLine()) != null)
                        {
                            name = name.Trim();
                            if (name.Length == 0 || name.Contains('/')) continue;
                            EnsureSymlink(Path.Combine(gitExecDir, name), gitLib);
                            linked++;
                        }
                    }
                }
                Android.Util.Log.Info(Tag, $"git-core: helper links={linked} e.g. git-upload-pack present={File.Exists(Path.Combine(gitExecDir, "git-upload-pack"))}");
            }

            // curl (the program) comes with the git payload; its library is git's anyway.
            string curlLib = Path.Combine(nativeDir, "libcurlexe.so");
            bool curlPresent = File.Exists(curlLib);
            if (curlPresent)
                EnsureSymlink(Path.Combine(binDir, "curl"), curlLib);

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
                // Which build this is, for `stinfo`: version + the git commit it was built from
                // (the SDK appends the commit to the informational version).
                ["ST_APP_VERSION"] = AppBuildVersion(),
            };
            if (bashPresent)
                env["SHELL"] = bashBin;
            if (gitPresent)
            {
                // Every one of these replaces a path compiled into git that points into
                // Termux's private folder. Unreadable there means FATAL for the first three.
                env["GIT_EXEC_PATH"] = gitExecDir;
                env["GIT_CONFIG_NOSYSTEM"] = "1";
                env["GIT_SSL_CAINFO"] = Path.Combine(filesDir, "etc", "cacert.pem"); // written by ExportTrustedCertificates
                env["GIT_ATTR_NOSYSTEM"] = "1";
                env["GIT_TEMPLATE_DIR"] = gitTemplateDir;
                // No pager is shipped, and git's compiled-in shell path (needed to start
                // one) is unreachable. Without this, `git log` and `git diff` print nothing.
                env["GIT_PAGER"] = "cat";
            }
            if (curlPresent)
                env["CURL_CA_BUNDLE"] = Path.Combine(filesDir, "etc", "cacert.pem"); // same file as GIT_SSL_CAINFO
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
            if (gitPresent)
                ToolSelfTest("git", Path.Combine(binDir, "git"), "--version");

            NodeAvailable = SelfTest(Path.Combine(binDir, "node"));
            if (NodeAvailable)
                ExportTrustedCertificates(Path.Combine(binDir, "node"), filesDir);

            SetupClaude(filesDir, homeDir, nativeDir);
            InstallPhoneHome(homeDir, binDir);
            if (InstallPython(filesDir, binDir))
                ToolSelfTest("python", Path.Combine(binDir, "python3"),
                    "-c \"import sys, ssl, json, subprocess, hashlib; print(sys.version.split()[0])\"");
            SetupClaudeNative(filesDir, binDir, nativeDir);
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
    /// <summary>
    /// Copies the phone-side tools (the briefing CLAUDE.md, the bus client, stpkg, tcat)
    /// from the app package into the home folder. Missing files are added and unedited old
    /// ones updated; a file the user or the session on the device edited is never
    /// overwritten (it rewrote bus.cjs and its CLAUDE.md once). Rule: PhoneHomeFiles.
    ///
    /// Until 2026-12-02 these were pushed by hand over adb once and lived only in the home
    /// folder. When the home folder was deleted with the app, a fresh session found "no
    /// package manager", no bus client and no briefing.
    /// </summary>
    private static void InstallPhoneHome(string homeDir, string binDir)
    {
        // Files on one line only work together: they are updated together or not at all.
        string[][] groups =
        {
            new[] { "CLAUDE.md" },
            new[] { "bus.cjs", "bus-http.cjs", "isogit.umd.js" },
            new[] { "stpkg.js", "stpkg-termux.js" },
            new[] { "tcat.js" },
        };
        int copied = 0, updated = 0, kept = 0, notBundled = 0;
        string shipped = "";
        try
        {
            using var list = Microsoft.Maui.Storage.FileSystem
                .OpenAppPackageFileAsync("phone-home/SHIPPED-VERSIONS.txt").GetAwaiter().GetResult();
            using var reader = new StreamReader(list);
            shipped = reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error(Tag, $"phone-home: list of shipped versions unreadable, old tools stay: {ex.Message}");
        }
        HelperFiles = null;
        var files = new PhoneHomeFiles(homeDir, Path.Combine(Path.GetDirectoryName(binDir)!, "phone-home-delivered.txt"), shipped);
        foreach (var names in groups)
        {
            try
            {
                var group = new List<(string, byte[])>();
                foreach (var name in names)
                {
                    try
                    {
                        using var asset = Microsoft.Maui.Storage.FileSystem
                            .OpenAppPackageFileAsync("phone-home/" + name).GetAwaiter().GetResult();
                        using var bundled = new MemoryStream();
                        asset.CopyTo(bundled);
                        group.Add((name, bundled.ToArray()));
                    }
                    catch (FileNotFoundException)
                    {
                        notBundled++;
                    }
                }
                foreach (var outcome in files.Install(group.ToArray()))
                    switch (outcome)
                    {
                        case PhoneHomeFiles.Outcome.Copied: copied++; break;
                        case PhoneHomeFiles.Outcome.Updated: updated++; break;
                        case PhoneHomeFiles.Outcome.KeptEdited or PhoneHomeFiles.Outcome.HeldBack: kept++; break;
                    }
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error(Tag, $"phone-home: could not install {string.Join(", ", names)}: {ex.Message}");
            }
        }
        foreach (var notice in files.Notices) Android.Util.Log.Info(Tag, $"phone-home: {notice}");
        HelperFiles = files;

        // stpkg launcher on PATH. Rewritten every start: it is two lines and owned by the app.
        try
        {
            string launcher = Path.Combine(binDir, "stpkg");
            File.WriteAllText(launcher, "#!/system/bin/sh\nexec node \"$HOME/stpkg.js\" \"$@\"\n");
            Android.Systems.Os.Chmod(launcher, 0x1ED); // 0755
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error(Tag, $"phone-home: stpkg launcher not written: {ex.Message}");
        }

        // stsettings: the optional-feature switches (owned by the app, so rewritten every start).
        try
        {
            CopyAsset("phone-home/stsettings", Path.Combine(binDir, "stsettings"), 0x1ED); // 0755
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error(Tag, $"phone-home: stsettings not installed: {ex.Message}");
        }

        // stinfo: one-look status (versions, running Claudes, free space, bus). Owned by the app.
        try
        {
            CopyAsset("phone-home/stinfo", Path.Combine(binDir, "stinfo"), 0x1ED); // 0755
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error(Tag, $"phone-home: stinfo not installed: {ex.Message}");
        }

        // st-storage: asks the app (OSC 1339) for file access, then links ~/storage. Owned by the app.
        try
        {
            CopyAsset("phone-home/st-storage", Path.Combine(binDir, "st-storage"), 0x1ED); // 0755
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error(Tag, $"phone-home: st-storage not installed: {ex.Message}");
        }

        // st-git-token + st-askpass: a repo's GitHub token out of .git/config into a mode-600 file.
        foreach (var script in new[] { "st-git-token", "st-askpass", "st-update", "st-gap-hook", "st-wake" })
        {
            try
            {
                CopyAsset($"phone-home/{script}", Path.Combine(binDir, script), 0x1ED); // 0755
            }
            catch (Exception ex)
            {
                Android.Util.Log.Error(Tag, $"phone-home: {script} not installed: {ex.Message}");
            }
        }

        Android.Util.Log.Info(Tag, $"phone-home: files={groups.Sum(group => group.Length)} copied={copied} updated={updated} kept_edited={kept} not_bundled={notBundled}");
    }

    /// <summary>
    /// PRELIMINARY Python (operator decision 2026-12-03, to be replaced later): CPython 3.13.11
    /// as a single Cosmopolitan "APE" file, the build the phone session got running first.
    /// Pure-Python packages and pip work; compiled extension modules do NOT (Cosmopolitan libc
    /// has no dlopen). See Native/python/fetch-python.sh for the source and the pin.
    ///
    /// The file is not ELF. The kernel refuses it (ENOEXEC) and the shell then runs its
    /// built-in loader stub, so it is always started through the sh wrapper written here,
    /// never directly. The wrapper also puts our site folder on PYTHONPATH, which loads
    /// sitecustomize.py: Android has no /etc/resolv.conf and Cosmopolitan's resolver cannot
    /// be pointed elsewhere, so the shim resolves names itself over UDP (written and tested
    /// on the device by the phone session, 2026-12-03).
    /// </summary>
    private static bool InstallPython(string filesDir, string binDir)
    {
        try
        {
            string pyDir = Path.Combine(filesDir, "python");
            string siteDir = Path.Combine(pyDir, "site");
            string exe = Path.Combine(pyDir, "python.com");
            Directory.CreateDirectory(siteDir);

            using (var asset = OpenAssetOrNull("python/python.com"))
            {
                if (asset == null)
                {
                    Android.Util.Log.Info(Tag, "python: not bundled (run Native/python/fetch-python.sh before building)");
                    return false;
                }
                // Asset streams cannot report their length, so a marker names the unpacked build.
                // Change PythonBuild together with the pin in fetch-python.sh.
                const string PythonBuild = "cpython-3.13.11-cosmo-20260119 sha256:44d6932b";
                string marker = Path.Combine(pyDir, "build.txt");
                bool current = File.Exists(exe) && File.Exists(marker) && File.ReadAllText(marker) == PythonBuild;
                if (!current)
                {
                    using (var output = File.Create(exe + ".tmp"))
                        asset.CopyTo(output);
                    File.Move(exe + ".tmp", exe, overwrite: true);
                    File.WriteAllText(marker, PythonBuild);
                    Android.Util.Log.Info(Tag, $"python: unpacked {PythonBuild}");
                }
            }
            Android.Systems.Os.Chmod(exe, 0x1ED); // 0755

            using (var shim = OpenAssetOrNull("python/sitecustomize.py"))
            {
                if (shim != null)
                {
                    using var output = File.Create(Path.Combine(siteDir, "sitecustomize.py"));
                    shim.CopyTo(output);
                }
                else
                {
                    Android.Util.Log.Error(Tag, "python: sitecustomize.py not bundled -- host names will not resolve");
                }
            }

            // Started THROUGH sh, not exec'd directly: the file begins with "MZqFpD='" (a Windows
            // header that is also a valid shell line), and mksh's exec refuses it outright
            // ("not executable: magic 4D5A", device 2026-12-03). sh runs that shell prefix, which
            // starts the real program. The phone session's own wrapper worked only because it
            // went through `env`, whose exec falls back to sh on its own.
            string wrapper = "#!/system/bin/sh\n" +
                $"PYTHONPATH=\"{siteDir}${{PYTHONPATH:+:$PYTHONPATH}}\" exec /system/bin/sh {exe} \"$@\"\n";
            foreach (var name in new[] { "python3", "python" })
            {
                string path = Path.Combine(binDir, name);
                if (!File.Exists(path) || File.ReadAllText(path) != wrapper)
                    File.WriteAllText(path, wrapper);
                Android.Systems.Os.Chmod(path, 0x1ED);
            }
            return true;
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error(Tag, $"python: install failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// CURRENT Claude Code (Anthropic's linux-arm64 build, glibc) -- TRIAL, proven by hand on the
    /// S10 2026-12-03 (README "Current Claude Code"). The ~400 MB binary is never bundled; the app
    /// only prepares what it needs and puts two commands on PATH:
    ///   claude-update  downloads a release, refuses it unless its sha256 matches Anthropic's
    ///                  manifest, repoints its loader at our glibc, start-tests it, switches over;
    ///   claude-new     starts the installed version.
    /// Prepared here: Termux's glibc (libc.so.6 patched to read files/resolv.conf etc.), the DNS
    /// preload, and resolv.conf/hosts/nsswitch.conf -- the last three only if MISSING, because a
    /// session may have edited them.
    /// </summary>
    private static void SetupClaudeNative(string filesDir, string binDir, string nativeDir)
    {
        try
        {
            if (!File.Exists(Path.Combine(nativeDir, "libpatchelf.so")))
            {
                Android.Util.Log.Info(Tag, "claude-native: not bundled (run Native/claude-glibc/fetch-claude-glibc.sh before building)");
                return;
            }
            string root = Path.Combine(filesDir, "claude-native");
            string libDir = Path.Combine(root, "lib");
            Directory.CreateDirectory(libDir);

            // Change together with fetch-claude-glibc.sh when glibc moves.
            const string GlibcBuild = "termux-glibc-2.44 etc-path->files/";
            string[] libs = { "ld-linux-aarch64.so.1", "libc.so.6", "libm.so.6", "libpthread.so.0", "libdl.so.2", "librt.so.1" };
            string marker = Path.Combine(libDir, "build.txt");
            bool current = File.Exists(marker) && File.ReadAllText(marker) == GlibcBuild
                           && libs.All(lib => File.Exists(Path.Combine(libDir, lib)));
            int unpacked = 0;
            if (!current)
            {
                foreach (var lib in libs)
                {
                    using var asset = OpenAssetOrNull("claude-glibc/" + lib);
                    if (asset == null)
                    {
                        Android.Util.Log.Error(Tag, $"claude-native: {lib} not bundled -- claude-new cannot start");
                        return;
                    }
                    string target = Path.Combine(libDir, lib);
                    using (var output = File.Create(target + ".tmp"))
                        asset.CopyTo(output);
                    File.Move(target + ".tmp", target, overwrite: true);
                    unpacked++;
                }
                File.WriteAllText(marker, GlibcBuild);
            }
            // The loader is started as a program; the libraries only need to be readable.
            Android.Systems.Os.Chmod(Path.Combine(libDir, "ld-linux-aarch64.so.1"), 0x1ED); // 0755

            CopyAsset("claude-glibc/setdns.js", Path.Combine(root, "setdns.js"), 0x1A4); // 0644
            var networkFiles = new (string name, string text)[]
            {
                ("resolv.conf", "nameserver 8.8.8.8\nnameserver 1.1.1.1\n"),
                ("hosts", "127.0.0.1 localhost\n::1 localhost ip6-localhost\n"),
                ("nsswitch.conf", "hosts: files dns\n"),
            };
            int written = 0;
            foreach (var (name, text) in networkFiles)
            {
                string path = Path.Combine(filesDir, name);
                if (File.Exists(path)) continue;
                File.WriteAllText(path, text);
                written++;
            }

            foreach (var command in new[] { "claude-update", "claude-new" })
                CopyAsset("claude-glibc/" + command, Path.Combine(binDir, command), 0x1ED);

            string installed = "none";
            try
            {
                string link = Path.Combine(root, "current");
                if (File.Exists(link))
                    installed = Path.GetFileName(new FileInfo(link).LinkTarget ?? "?");
            }
            catch (Exception) { installed = "unreadable"; }
            Android.Util.Log.Info(Tag, $"claude-native: glibc {(current ? "kept" : $"unpacked={unpacked}")} " +
                $"network-files-written={written} installed={installed}");
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error(Tag, $"claude-native: setup failed: {ex.Message}");
        }
    }

    /// <summary>Copies an asset to a file (line endings forced to LF for scripts) and sets its mode.</summary>
    private static void CopyAsset(string logicalName, string target, int mode)
    {
        using var asset = OpenAssetOrNull(logicalName)
            ?? throw new FileNotFoundException("asset not bundled: " + logicalName);
        using var reader = new StreamReader(asset);
        string text = reader.ReadToEnd().Replace("\r\n", "\n");
        if (!File.Exists(target) || File.ReadAllText(target) != text)
            File.WriteAllText(target, text);
        Android.Systems.Os.Chmod(target, mode);
    }

    private static Stream? OpenAssetOrNull(string logicalName)
    {
        try
        {
            return Microsoft.Maui.Storage.FileSystem.OpenAppPackageFileAsync(logicalName).GetAwaiter().GetResult();
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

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
        // No `claude` alias any more (2026-12-06): an alias wins over PATH in an interactive mksh,
        // so the launcher below -- which also sets the per-session BUS_ID -- never ran in a tab.
        // Command history (operator 2026-12-14: arrow up/down through earlier commands, like
        // PowerShell). Without HISTFILE, mksh keeps history only inside one tab and loses it when
        // the tab closes or Android kills the app. With it, mksh appends each command to the file
        // as it is entered, and every tab shares it. `set -o emacs` = the arrow-key editing mode.
        string rcBody = "cd \"$HOME\"\n" +
                        "HISTFILE=\"$HOME/.mksh_history\"\n" +
                        "HISTSIZE=5000\n" +
                        "set -o emacs\n";
        if (!File.Exists(rc) || File.ReadAllText(rc) != rcBody)
            File.WriteAllText(rc, rcBody);
        Android.Systems.Os.Setenv("ENV", rc, true);
        Environment.SetEnvironmentVariable("ENV", rc);

        // The alias exists only in an interactive mksh. A script (`sh probe.sh`), bash, or a
        // Claude Code Bash tool call found no `claude` at all: "claude: inaccessible or not
        // found" (seen on the device 2026-12-02). A real launcher on PATH works everywhere.
        try
        {
            string launcher = Path.Combine(filesDir, "bin", "claude");
            // AI support (`stsettings ai on`, file files/settings/ai-support): its own bus name
            // per session, so two sessions never share one (phone wishlist P2).
            string settings = Path.Combine(filesDir, "settings");
            string launcherBody = "#!/system/bin/sh\n" +
                $"if [ -z \"$BUS_ID\" ] && [ -e {settings}/ai-support ]; then\n" +
                "  BUS_ID=\"phone-claude-$(od -An -N2 -tx1 /dev/urandom | tr -d ' \\n')\"; export BUS_ID\n" +
                "fi\n" +
                $"USE_BUILTIN_RIPGREP=0 DISABLE_AUTOUPDATER=1 {browserEnv}exec {nodePath} {cliJs} \"$@\"\n";
            if (!File.Exists(launcher) || File.ReadAllText(launcher) != launcherBody)
                File.WriteAllText(launcher, launcherBody);
            Android.Systems.Os.Chmod(launcher, 0x1ED); // 0755
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error(Tag, $"claude launcher not written: {ex.Message}");
        }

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
    /// points SSL_CERT_FILE at it.
    ///
    /// NOT NODE_EXTRA_CA_CERTS. That was set too at first, and Claude Code 2.1.112 then
    /// failed every API request with UND_ERR_INVALID_ARG while a plain fetch() in the same
    /// environment got its HTTP 401: with that variable present Claude Code builds its own
    /// connection object, and this Node rejects it. Unsetting it on the device made
    /// Claude Code answer (session file: 1 answer, 0 API errors). SSL_CERT_FILE alone is
    /// enough for Node and is also what curl and git read.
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

            Android.Systems.Os.Setenv("SSL_CERT_FILE", bundlePath, true);
            Environment.SetEnvironmentVariable("SSL_CERT_FILE", bundlePath);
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

    /// <summary>"1.0 (a42fe72)": display version + short commit of the build, or what is known.</summary>
    internal static string AppBuildVersion()
    {
        string display = AppInfo.Current.VersionString;
        string? info = typeof(NodeRuntimeService).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        int plus = info?.IndexOf('+') ?? -1;
        if (info is null || plus < 0) return $"{display} (commit unknown)";
        string commit = info[(plus + 1)..];
        return $"{display} ({(commit.Length > 7 ? commit[..7] : commit)})";
    }
}
