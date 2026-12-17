using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using Boo.Ai;

namespace Boo.Services;

/// <summary>
/// What usually fails outside BooSight (a busy port, WSL not installed, virtualisation off, WebView2,
/// an AI not signed in…): recognises it, says it in one sentence and brings the fix. See <see cref="Trouble"/>.
/// Nothing is done behind your back: whatever needs admin rights is asked by Windows, and long jobs are shown in a terminal.
/// </summary>
public static class Doctor
{
    // ─────────────────────────── Run without hanging ───────────────────────────

    /// <summary>Runs and returns the exit code and what it wrote (stdout + stderr). -999 if it timed out.</summary>
    public static async Task<(int Exit, string Output)> RunAsync(string exe, string args, int timeoutMs = 15000)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException(Loc.F("Couldn't run {0}.", exe));
        var stdout = ReadAllAsync(p.StandardOutput.BaseStream);
        var stderr = ReadAllAsync(p.StandardError.BaseStream);
        using var cts = new CancellationTokenSource(timeoutMs);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { /* ya ha terminado */ }
            return (-999, Loc.T("It took too long."));
        }
        return (p.ExitCode, (Decode(await stdout) + "\n" + Decode(await stderr)).Trim());
    }

    private static async Task<byte[]> ReadAllAsync(Stream s)
    {
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms);
        return ms.ToArray();
    }

    /// <summary>wsl.exe writes UTF-16; the rest, UTF-8.</summary>
    private static string Decode(byte[] b) =>
        b.Length > 1 && Array.IndexOf(b, (byte)0) >= 0 ? Encoding.Unicode.GetString(b).Replace("\0", "") : Encoding.UTF8.GetString(b);

    /// <summary>
    /// A PowerShell script as administrator, in a visible window (Windows asks for permission first).
    /// Returns the exit code, or null if you said no.
    /// </summary>
    public static async Task<int?> RunAsAdminAsync(string title, string script)
    {
        var full = $"$host.UI.RawUI.WindowTitle = 'BooSight · {Ps(title)}'; " +
                   $"Write-Host '> {Ps(script)}' -ForegroundColor DarkGray; Write-Host ''; " +
                   $"{script}; $code = $LASTEXITCODE; " +
                   $"Write-Host ''; Write-Host '{Ps(Loc.T("Done. You can go back to BooSight."))}' -ForegroundColor Green; Start-Sleep -Seconds 3; exit $code";
        var psi = new ProcessStartInfo("powershell.exe",
            $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(full))}")
        {
            UseShellExecute = true, Verb = "runas",
        };
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return null;
            await p.WaitForExitAsync();
            return p.ExitCode;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return null; } // «No» in Windows' prompt
    }

    private static string Ps(string s) => Services.PsQuote.Escape(s);

    /// <summary>Before restarting the computer: warn and allow cancelling.</summary>
    private static bool Ask(string text, string title) =>
        Views.BooDialog.Confirm(null, title, text, Loc.T("Restart now"), tone: Views.DialogTone.Warning);

    /// <summary>Things that only finish by restarting Windows: offer a restart (warning to save first).</summary>
    public static void OfferRestart(string why) =>
        Troubles.Report(new Trouble("restart", why, Loc.T("Restart now"), _ =>
        {
            if (!Ask(Loc.T("Windows will restart in a few seconds. Save whatever you have open in other programs."), Loc.T("Restart Windows")))
                return Task.FromResult<string?>(Loc.T("Whenever you're ready: restart Windows to finish."));
            Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 10 /d p:4:2") { UseShellExecute = false, CreateNoWindow = true });
            return Task.FromResult<string?>(null);
        }));

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { BooLog.Error("abrir " + url, ex); }
    }

    // ─────────────────────────── Everyday errors, in human language ───────────────────────────

    /// <summary>Why it failed, in words («another program has it open»). The technical part goes separately, in <see cref="Technical"/>.</summary>
    public static string Why(Exception ex) => ex switch
    {
        UnauthorizedAccessException => Loc.T("Windows won't let it write there (it's read-only or you don't have permission)"),
        DirectoryNotFoundException => Loc.T("the folder no longer exists"),
        FileNotFoundException => Loc.T("the file no longer exists"),
        PathTooLongException => Loc.T("the path is too long for Windows"),
        IOException io when (io.HResult & 0xFFFF) is 32 or 33 => Loc.T("another program has it open and locked"),
        IOException io when (io.HResult & 0xFFFF) is 39 or 112 => Loc.T("the disk is full"),
        Win32Exception { NativeErrorCode: 2 or 3 } => Loc.T("the program can't be found on your computer"),
        Win32Exception { NativeErrorCode: 5 } => Loc.T("Windows doesn't allow opening it"),
        Win32Exception { NativeErrorCode: 1223 } => Loc.T("you cancelled it"),
        System.Text.Json.JsonException => Loc.T("the file has a format that can't be understood"),
        HttpRequestException => Loc.T("there's no connection to the server"),
        TaskCanceledException or TimeoutException => Loc.T("it took too long"),
        System.Runtime.InteropServices.COMException => Loc.T("another program is using the clipboard"),
        // Ours are already written for humans, and in the interface language («Claude Code is needed…»).
        InvalidOperationException when LooksSpanish(ex.Message) || ThrownByBooSight(ex) => ex.Message.TrimEnd('.', ' '),
        _ => Loc.T("something went wrong along the way"),
    };

    public static string Technical(Exception ex) =>
        $"{ex.GetType().Name}: {ex.Message}" + (ex.InnerException is { } inner && inner != ex ? $"\n{inner.GetType().Name}: {inner.Message}" : "");

    private static bool ThrownByBooSight(Exception ex) =>
        ex.TargetSite?.DeclaringType?.FullName?.StartsWith("Boo.", StringComparison.Ordinal) == true;

    private static bool LooksSpanish(string s) =>
        s.Any(c => "áéíóúñ¿¡".Contains(c)) || s.StartsWith("No ", StringComparison.Ordinal) || s.StartsWith("Hace falta", StringComparison.Ordinal);

    /// <summary>«Couldn't X: because Y.», with the technical part folded and, if possible, the fix.</summary>
    public static Trouble Failed(string what, Exception ex, string? fixLabel = null, Func<IProgress<string>, Task<string?>>? fix = null) =>
        new(what, $"{what}: {Why(ex)}.", fixLabel, fix) { Detail = Technical(ex) };

    /// <summary>A file wasn't saved. Read-only: the flag is removed and it's saved. Locked: «Retry» when it's released.</summary>
    public static Trouble SaveFailed(string path, Exception ex, Func<bool> retry)
    {
        var name = Path.GetFileName(path);
        bool readOnly = File.Exists(path) && new FileInfo(path).IsReadOnly;
        if (readOnly)
            return new Trouble("save:" + path, Loc.F("{0} wasn't saved: the file is marked as read-only.", name),
                Loc.T("Remove “read-only” and save"), _ =>
                {
                    File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
                    return Task.FromResult(retry() ? null : Loc.F("{0} still isn't saved.", name));
                }) { Detail = Technical(ex) };
        return new Trouble("save:" + path, Loc.F("{0} wasn't saved: {1}.", name, Why(ex)), Loc.T("Retry"),
            _ => Task.FromResult(retry() ? null : Loc.F("{0} still isn't saved: {1}.", name, Why(ex)))) { Detail = Technical(ex) };
    }

    // ─────────────────────────── BooSight's server port ───────────────────────────

    public static bool IsPortInUse(Exception ex)
    {
        if (ex is AggregateException agg && agg.InnerExceptions.Any(IsPortInUse)) return true;
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse }) return true;
            if (e.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public sealed record PortOwner(int Pid, string Name, string Exe);

    /// <summary>Which program listens on that port on this machine (netstat), or null if unknown.</summary>
    public static async Task<PortOwner?> PortOwnerAsync(int port)
    {
        try
        {
            var (_, v4) = await RunAsync("netstat.exe", "-ano -p TCP", 8000);
            var (_, v6) = await RunAsync("netstat.exe", "-ano -p TCPv6", 8000);
            foreach (var line in (v4 + "\n" + v6).Split('\n'))
            {
                var c = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                // TCP  127.0.0.1:3939  0.0.0.0:0  LISTENING  1234   (the state is localised: look at the remote address «:0»)
                if (c.Length < 5 || c[0] != "TCP" || !c[1].EndsWith(":" + port) || !c[2].EndsWith(":0")) continue;
                if (!int.TryParse(c[^1], out var pid) || pid <= 0) continue;
                try
                {
                    using var p = Process.GetProcessById(pid);
                    string exe = p.ProcessName + ".exe";
                    string name = p.ProcessName;
                    try { if (p.MainModule?.FileVersionInfo.FileDescription is { Length: > 0 } d) name = d; } catch { /* sin permiso para verlo */ }
                    return new PortOwner(pid, name, exe);
                }
                catch (ArgumentException) { return new PortOwner(pid, Loc.F("process {0}", pid), ""); }
            }
        }
        catch (Exception ex) { BooLog.Error("who's using the port", ex); }
        return null;
    }

    /// <summary>The first free port after <paramref name="from"/> (on IPv4 and IPv6, as Kestrel listens).</summary>
    public static int FreePort(int from)
    {
        for (int p = from + 1; p < from + 400 && p < 65535; p++)
            if (IsFree(IPAddress.Loopback, p) && IsFree(IPAddress.IPv6Loopback, p)) return p;
        return from + 1;

        static bool IsFree(IPAddress ip, int port)
        {
            try { var l = new TcpListener(ip, port); l.Start(); l.Stop(); return true; }
            catch (SocketException ex) { return ex.SocketErrorCode == SocketError.AddressFamilyNotSupported; }
        }
    }

    /// <summary>
    /// After changing the port: already connected AIs have the old address written down. It's changed in the configuration of
    /// each known project and in yours (Claude Code, Codex, Gemini), and in the rules in CLAUDE.md / AGENTS.md.
    /// </summary>
    public static int RepointPort(int oldPort, int newPort, AppSettings settings)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var files = new List<string>
        {
            Path.Combine(home, ".claude.json"),
            Path.Combine(home, ".codex", "config.toml"),
            Path.Combine(home, ".gemini", "settings.json"),
        };
        foreach (var root in ProjectConnector.KnownRoots(settings))
        {
            files.Add(Path.Combine(root, ".mcp.json"));
            files.Add(Path.Combine(root, ".gemini", "settings.json"));
            files.Add(Path.Combine(root, ".codex", "config.toml"));
            files.Add(Path.Combine(root, ".claude", "settings.local.json")); // the session handoff hook
        }
        int changed = 0;
        foreach (var f in files.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!File.Exists(f)) continue;
                var text = File.ReadAllText(f);
                var next = text.Replace($"localhost:{oldPort}/mcp", $"localhost:{newPort}/mcp")
                               .Replace($"127.0.0.1:{oldPort}/mcp", $"127.0.0.1:{newPort}/mcp")
                               .Replace($"localhost:{oldPort}/api/", $"localhost:{newPort}/api/");
                if (next == text) continue;
                File.WriteAllText(f, next);
                changed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { BooLog.Error("change the port in " + f, ex); }
        }
        changed += ProjectConnector.RefreshKnownProjects(settings);
        return changed;
    }

    /// <summary>
    /// The server didn't start. <paramref name="tryStart"/> tries again and returns the error, or null if it starts.
    /// </summary>
    public static async Task<Trouble> ServerFailedAsync(Exception ex, SettingsStore settings, Func<Task<Exception?>> tryStart)
    {
        var raw = ex.GetBaseException().Message;
        if (!IsPortInUse(ex))
            return new Trouble("server", Loc.T("The BooSight server didn't start, so AIs can't send you explanations."),
                Loc.T("Retry"), async _ => await tryStart() is { } e ? Loc.T("It still won't start: ") + Trouble.Short(e.GetBaseException().Message) : null)
            { Detail = raw };

        int port = settings.Current.Port;
        int free = FreePort(port);
        var owner = await PortOwnerAsync(port);

        async Task<string?> MovePort(IProgress<string> progress)
        {
            progress.Report(Loc.F("Switching to port {0}…", free));
            var next = settings.Current.Copy();
            next.Port = free;
            settings.Save(next);
            if (await tryStart() is { } e) return Loc.T("It still won't start: ") + Trouble.Short(e.GetBaseException().Message);
            progress.Report(Loc.T("Telling your projects about the new address…"));
            await Task.Run(() => RepointPort(port, free, next));
            return null;
        }

        async Task<string?> CloseOwner(IProgress<string> progress)
        {
            progress.Report(Loc.F("Closing {0}…", owner!.Name));
            using (var p = Process.GetProcessById(owner.Pid)) { p.Kill(true); await p.WaitForExitAsync(); }
            await Task.Delay(400); // Windows releases the port a moment later
            return await tryStart() is { } e ? Loc.T("It still won't start: ") + Trouble.Short(e.GetBaseException().Message) : null;
        }

        // The most common case: the pre-rename Boo (or another BooSight) is still open.
        if (owner is not null && owner.Pid != Environment.ProcessId &&
            owner.Exe is "Boo.exe" or "BooSight.exe" or "boo.exe" or "boosight.exe")
        {
            var who = owner.Exe.StartsWith("Boo.", StringComparison.OrdinalIgnoreCase) ? Loc.T("the old Boo") : Loc.T("another BooSight");
            return new Trouble("server", Loc.F("{0} is still open and has port {1}, so this one can't receive explanations.", who, port),
                Loc.T("Close it and continue"), CloseOwner) { Detail = raw };
        }

        bool canClose = owner is not null && owner.Pid > 4 && owner.Pid != Environment.ProcessId && owner.Exe is not ("svchost.exe" or "System.exe" or "lsass.exe" or "wininit.exe" or "services.exe");
        var program = owner is null ? Loc.T("another program") : owner.Name;
        return new Trouble("server", Loc.F("Port {0} is being used by {1}, so the BooSight server didn't start.", port, program),
            Loc.F("Use port {0}", free), MovePort)
        {
            Detail = raw + (owner is null ? "" : $" · {owner.Exe} (PID {owner.Pid})"),
            AltLabel = canClose ? Loc.F("Close {0}", owner!.Name) : null,
            Alt = canClose ? () => _ = RunDetached(CloseOwner, "cerrar " + owner!.Exe) : null,
        };
    }

    /// <summary>A fix launched from the secondary button: if it doesn't work, notify again.</summary>
    private static async Task RunDetached(Func<IProgress<string>, Task<string?>> fix, string what)
    {
        try
        {
            if (await fix(new Progress<string>(_ => { })) is { } left) Troubles.Report(new Trouble("server", left));
        }
        catch (Exception ex)
        {
            BooLog.Error(what, ex);
            Troubles.Report(new Trouble("server", Loc.T("It didn't work: ") + Trouble.Short(ex.Message)));
        }
    }

    // ─────────────────────────── The terminal: WSL, virtualisation, the chosen shell ───────────────────────────

    private static DateTime _wslOkUntil;
    private const string VirtualizationHelp = "https://support.microsoft.com/windows/enable-virtualization-on-windows-c5578302-6e43-4b4b-a449-8ced115f58e1";

    /// <summary>
    /// Does WSL start? If not, why (not installed, no Linux, virtualisation off in the BIOS or in Windows) and its fix.
    /// <paramref name="runInTerminal"/> opens a BooSight terminal (with PowerShell) that runs that command.
    /// </summary>
    public static async Task<Trouble?> CheckWslAsync(Action<string> runInTerminal)
    {
        if (DateTime.Now < _wslOkUntil) return null;
        var meanwhile = Loc.T("Meanwhile, the terminal opens with PowerShell.");
        var wsl = Path.Combine(Environment.SystemDirectory, "wsl.exe");

        Trouble NotInstalled(string? detail) => new("wsl", Loc.T("WSL isn't installed on this computer."), Loc.T("Install it"), async progress =>
        {
            progress.Report(Loc.T("Installing WSL (Windows will ask for permission; it takes a few minutes)…"));
            var code = await RunAsAdminAsync(Loc.T("Install WSL"), "wsl.exe --install");
            if (code is null) return Loc.T("WSL can't be installed without administrator permission.");
            OfferRestart(Loc.T("Restart Windows to finish installing WSL."));
            return null;
        }) { Detail = detail, Status = meanwhile };

        if (!File.Exists(wsl)) return NotInstalled(null);

        var (statusExit, status) = await RunAsync(wsl, "--status", 15000);
        if (statusExit != 0 && (status.Contains("--install") || status.Contains("no está instalado", StringComparison.OrdinalIgnoreCase)
                                || status.Contains("not installed", StringComparison.OrdinalIgnoreCase)))
            return NotInstalled(First(status));

        var (_, list) = await RunAsync(wsl, "-l -q", 15000);
        var distros = list.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.Contains(' ') && l.Length < 60).ToList();
        if (distros.Count == 0)
            return new Trouble("wsl", Loc.T("WSL is installed, but it doesn't have any Linux yet."), Loc.T("Install Ubuntu"), _ =>
            {
                runInTerminal("wsl.exe --install -d Ubuntu");
                return Task.FromResult<string?>(Loc.T("Installing Ubuntu in the terminal below: at the end it asks you for a Linux username and password."));
            }) { Detail = First(list), Status = meanwhile };

        var (runExit, run) = await RunAsync(wsl, "-e true", 45000);
        if (runExit == 0) { _wslOkUntil = DateTime.Now.AddMinutes(30); return null; }

        return await Task.Run(Virtualization) switch
        {
            "bios" => new Trouble("wsl", Loc.T("Virtualization is turned off in the computer's BIOS, and WSL needs it to start."),
                Loc.T("Restart into the BIOS"), async _ =>
                {
                    if (!Ask(Loc.T("The computer restarts into the BIOS (UEFI). There, look for “Virtualization”, “Intel VT-x” or “SVM Mode”, ") +
                             Loc.T("set it to “Enabled” and save (usually F10).\n\nSave whatever you have open first."), Loc.T("Turn on virtualization")))
                        return Loc.T("Whenever you're ready: turn on virtualization in the BIOS.");
                    var (exit, output) = await RunAsync("shutdown.exe", "/r /fw /t 10", 8000);
                    return exit == 0 ? null : Loc.T("This computer doesn't allow entering the BIOS from Windows: enter it when you turn it on (usually F2, F10 or Del).");
                })
                { Detail = First(run), Status = meanwhile, AltLabel = Loc.T("How to do it"), Alt = () => OpenUrl(VirtualizationHelp) },

            "plataforma" => new Trouble("wsl", Loc.T("Windows' Virtual Machine Platform, which WSL needs, isn't turned on."), Loc.T("Turn it on"), async progress =>
            {
                progress.Report(Loc.T("Turning it on (Windows will ask for permission)…"));
                var code = await RunAsAdminAsync(Loc.T("Turn on the Virtual Machine Platform"),
                    "dism.exe /online /enable-feature /featurename:VirtualMachinePlatform /all /norestart");
                if (code is null) return Loc.T("It can't be turned on without administrator permission.");
                if (code is not (0 or 3010)) return Loc.F("Windows couldn't turn it on (code {0}).", code);
                OfferRestart(Loc.T("Restart Windows to finish turning on virtualization."));
                return null;
            }) { Detail = First(run), Status = meanwhile },

            "hipervisor" => new Trouble("wsl", Loc.T("Windows starts with virtualization turned off, and WSL needs it."), Loc.T("Turn it on"), async progress =>
            {
                progress.Report(Loc.T("Turning it on (Windows will ask for permission)…"));
                var code = await RunAsAdminAsync(Loc.T("Turn on virtualization at startup"), "bcdedit.exe /set hypervisorlaunchtype auto");
                if (code is null) return Loc.T("It can't be turned on without administrator permission.");
                if (code != 0) return Loc.F("Windows couldn't turn it on (code {0}).", code);
                OfferRestart(Loc.T("Restart Windows so WSL can start."));
                return null;
            }) { Detail = First(run), Status = meanwhile },

            _ => new Trouble("wsl", Loc.T("WSL is installed but doesn't start."), Loc.T("Update WSL"), async progress =>
            {
                progress.Report(Loc.T("Updating WSL (Windows will ask for permission)…"));
                if (await RunAsAdminAsync(Loc.T("Update WSL"), "wsl.exe --update") is null) return Loc.T("It can't be updated without administrator permission.");
                var (again, _) = await RunAsync(wsl, "-e true", 45000);
                if (again == 0) { _wslOkUntil = DateTime.Now.AddMinutes(30); return null; }
                OfferRestart(Loc.T("WSL still won't start: restart Windows and try again."));
                return null;
            }) { Detail = First(run), Status = meanwhile },
        };
    }

    /// <summary>«ok», «bios» (off in the firmware), «plataforma» (Windows feature missing) or «hipervisor» (Windows doesn't start it).</summary>
    private static string Virtualization()
    {
        if (Wmi<bool>("SELECT HypervisorPresent FROM Win32_ComputerSystem", "HypervisorPresent") == true) return "ok";
        if (Wmi<bool>("SELECT VirtualizationFirmwareEnabled FROM Win32_Processor", "VirtualizationFirmwareEnabled") == false) return "bios";
        if (Wmi<uint>("SELECT InstallState FROM Win32_OptionalFeature WHERE Name='VirtualMachinePlatform'", "InstallState") is not 1u) return "plataforma";
        return "hipervisor";
    }

    private static T? Wmi<T>(string query, string property) where T : struct
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(query);
            foreach (ManagementObject o in searcher.Get())
                using (o)
                    if (o[property] is T v) return v;
        }
        catch (Exception ex) { BooLog.Error("WMI " + property, ex); }
        return null;
    }

    private static string? First(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() is { } l ? Trouble.Short(l) : null;

    /// <summary>The chosen terminal is no longer installed (another one opens). Null if it is, or if it's WSL (<see cref="CheckWslAsync"/> checks that).</summary>
    public static Trouble? MissingShell(string? chosen, Action<string> runInTerminal)
    {
        if (chosen is null or "wsl" || Habits.Shells().Any(s => s.Id == chosen)) return null;
        var (name, package) = chosen switch
        {
            "pwsh" => ("PowerShell 7", "Microsoft.PowerShell"),
            "gitbash" => (Loc.T("Git Bash"), "Git.Git"),
            _ => (chosen, (string?)null),
        };
        return new Trouble("shell", Loc.F("{0} is no longer on your computer, so the terminal opens with {1}.", name, Habits.ShellFor(null).Name),
            package is null ? null : Loc.F("Install {0}", name), _ =>
            {
                runInTerminal($"winget install -e --id {package} --accept-source-agreements --accept-package-agreements");
                return Task.FromResult<string?>(Loc.F("Installing {0} in the terminal below. When it finishes, open a new terminal.", name));
            });
    }

    // ─────────────────────────── WebView2 (the built-in browser and the diagrams) ───────────────────────────

    /// <param name="retry">Tries opening it again; true if it works now.</param>
    public static Trouble WebView2(Exception ex, Func<Task<bool>> retry)
    {
        bool missing = ex is Microsoft.Web.WebView2.Core.WebView2RuntimeNotFoundException ||
                       ex.GetBaseException() is Microsoft.Web.WebView2.Core.WebView2RuntimeNotFoundException;
        if (!missing)
            return new Trouble("webview2", Loc.T("The built-in browser didn't start."), Loc.T("Retry"),
                async _ => await retry() ? null : Loc.T("It still won't start. Close BooSight and open it again.")) { Detail = ex.Message };

        return new Trouble("webview2", Loc.T("WebView2 is missing: it's the Windows component BooSight uses to show web pages."), Loc.T("Install it@@f"), async progress =>
        {
            var file = Path.Combine(Path.GetTempPath(), "MicrosoftEdgeWebview2Setup.exe");
            using (var http = new HttpClient())
                await Honest.DownloadAsync(http, "https://go.microsoft.com/fwlink/p/?LinkId=2124703", file,
                    (done, total) => progress.Report(Loc.T("Downloading… ") + (total is long t && t > 0 ? Honest.Of(done, t) : Honest.Size(done))));
            progress.Report(Loc.T("Installing…"));
            using (var p = Process.Start(new ProcessStartInfo(file, "/silent /install") { UseShellExecute = true }))
                if (p is not null) await p.WaitForExitAsync();
            return await retry() ? null : Loc.T("Installed. Close BooSight and open it again to use it.");
        }) { Detail = ex.Message };
    }

    // ─────────────────────────── Ollama ───────────────────────────

    public static string? OllamaExe()
    {
        if (ProcessRunner.FindOnPath("ollama") is { } onPath) return onPath;
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama", "ollama.exe");
        return File.Exists(local) ? local : null;
    }

    public static async Task<bool> OllamaUpAsync()
    {
        using var probe = new TcpClient();
        try
        {
            var connect = probe.ConnectAsync(IPAddress.Loopback, 11434);
            _ = connect.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); // so no unobserved error is left
            return await Task.WhenAny(connect, Task.Delay(400)) == connect && probe.Connected;
        }
        catch (SocketException) { return false; }
    }

    /// <summary>Starts Ollama (its tray app if present; otherwise «ollama serve» without a window) and waits for it to answer.</summary>
    public static async Task<bool> StartOllamaAsync(IProgress<string> progress)
    {
        if (await OllamaUpAsync()) return true;
        if (OllamaExe() is not { } exe) return false;
        progress.Report(Loc.T("Starting Ollama…"));
        var app = Path.Combine(Path.GetDirectoryName(exe)!, "ollama app.exe");
        if (File.Exists(app)) Process.Start(new ProcessStartInfo(app) { UseShellExecute = true });
        else Process.Start(new ProcessStartInfo(exe, "serve") { UseShellExecute = false, CreateNoWindow = true });
        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(500);
            if (await OllamaUpAsync()) return true;
        }
        return false;
    }

    /// <summary>You use Ollama, it's installed and off: its models don't show in the list. <paramref name="reload"/> reloads it.</summary>
    public static async Task<Trouble?> CheckOllamaAsync(AppSettings settings, Func<Task> reload)
    {
        if (settings.FavoriteProvider?.StartsWith("Ollama", StringComparison.OrdinalIgnoreCase) != true) return null;
        if (OllamaExe() is null || await OllamaUpAsync()) return null;
        return new Trouble("ollama", Loc.T("Ollama is off, so your local models don't show up in the list."), Loc.T("Start it"), async progress =>
        {
            if (!await StartOllamaAsync(progress)) return Loc.T("Ollama didn't start. Open it from the Start menu.");
            await reload();
            return null;
        });
    }

    // ─────────────────────────── AI errors in the chat ───────────────────────────

    private static readonly string[] SignInWords =
    [
        "/login", "not logged in", "please log in", "invalid api key", "authentication_error", "oauth token has expired",
        "token expired", "unauthorized", " 401", "401 ", "no has iniciado sesión", "not authenticated",
        "failed to authenticate", "auth login", "sign in again", "cannot be renewed", "login has expired", "session expired",
    ];

    /// <summary>The AI isn't signed in, or its session expired (whatever words its CLI uses this month).</summary>
    public static bool IsSignInError(string raw)
    {
        var t = raw.ToLowerInvariant();
        return SignInWords.Any(w => t.Contains(w, StringComparison.Ordinal));
    }

    /// <summary>
    /// Claude Code's session expired (or it isn't signed in): a notice that stays, in every BooSight window, until you
    /// sign in again. Found without waiting for anything to fail: see <see cref="ClaudeSignIn"/>.
    /// </summary>
    public static Trouble ClaudeSignInTrouble(string message, string? raw)
    {
        var agent = AgentInstaller.All[0];
        return new Trouble(ClaudeSignInId, message, Loc.T("Sign in"), async progress =>
        {
            await AgentInstaller.RunInTerminalAsync(Loc.F("Sign in to {0}", agent.Name), AgentInstaller.LoginScript(agent));
            await Ai.ClaudeSignIn.CheckAsync(); // confirms it (and shows the notice again if it still isn't signed in)
            return null;
        }) { Detail = raw };
    }

    public const string ClaudeSignInId = "signin:claude";

    /// <summary>
    /// A recognised AI error, in one sentence and with its fix. Null if not recognised (shown as is).
    /// </summary>
    /// <param name="retry">Sends the last message again.</param>
    /// <param name="openApis">Opens the APIs window (to change a key).</param>
    /// <param name="useOther">Switches to another available AI and resends; returns its name, or null if there's no other.</param>
    public static Trouble? FromAgentError(string raw, string provider, Func<Task> retry, Action openApis, Func<Task<string?>> useOther)
    {
        var t = raw.ToLowerInvariant();
        bool Has(params string[] words) => words.Any(w => t.Contains(w, StringComparison.Ordinal));
        var agent = AgentInstaller.All.FirstOrDefault(a => provider.StartsWith(a.Name, StringComparison.OrdinalIgnoreCase));
        async Task<string?> Retry(IProgress<string> _) { await retry(); return null; }
        async Task<string?> Other(IProgress<string> _) => await useOther() is null ? Loc.T("You don't have another AI installed. You can add one with “Agents…”.") : null;

        if (provider.StartsWith("Ollama", StringComparison.OrdinalIgnoreCase) &&
            Has("11434", "refused", "rechazado", "denegó", "no se puede establecer", "connection"))
            return new Trouble("ai", Loc.T("Ollama is off, so it can't answer."), Loc.T("Start it and retry"), async progress =>
            {
                if (!await StartOllamaAsync(progress)) return Loc.T("Ollama didn't start. Open it from the Start menu and send again.");
                await retry();
                return null;
            }) { Detail = raw };

        if (IsSignInError(raw))
            return agent is not null
                ? new Trouble("ai", Loc.F("{0} isn't signed in, or the session expired.", agent.Name), Loc.T("Sign in"), async _ =>
                {
                    await AgentInstaller.RunInTerminalAsync(Loc.F("Sign in to {0}", agent.Name), AgentInstaller.LoginScript(agent));
                    await retry();
                    return null;
                }) { Detail = raw }
                : new Trouble("ai", Loc.F("The API key for {0} isn't valid or has expired.", provider), Loc.T("Change the key"), _ =>
                {
                    openApis();
                    return Task.FromResult<string?>(null);
                }) { Detail = raw };

        if (agent is not null && Has("cannot find the file", "no puede encontrar el archivo", "is not recognized", "no se reconoce", "enoent"))
            return new Trouble("ai", Loc.F("{0} isn't installed, or it was moved.", agent.Name), Loc.T("Install it"), async _ =>
            {
                await AgentInstaller.RunInTerminalAsync(Loc.F("Install {0}", agent.Name), AgentInstaller.InstallScript(agent));
                await retry();
                return null;
            }) { Detail = raw };

        if (Has("429", "rate limit", "rate_limit", "usage limit", "limit reached", "too many requests", "quota", "hit your limit"))
            return new Trouble("ai", Loc.F("You've reached the usage limit of {0} for now.", provider), Loc.T("Continue with another AI"), Other) { Detail = raw };

        if (Has("overloaded", " 529", " 503", "service unavailable", "internal server error", " 502", "bad gateway"))
            return new Trouble("ai", Loc.F("{0}'s servers are overloaded right now.", provider), Loc.T("Retry"), Retry)
                { Detail = raw, AltLabel = Loc.T("Continue with another AI"), Alt = () => _ = useOther() };

        if (Has("no such host", "nombre de host", "enotfound", "getaddrinfo", "network is unreachable", "econnreset", "etimedout",
                "timed out", "tiempo de espera", "unable to connect", "fetch failed", "connection error", "no se puede resolver",
                "stream disconnected", "error sending request", "connection closed", "connection reset"))
            return new Trouble("ai", Loc.F("Can't reach {0}: it looks like there's no internet connection.", provider), Loc.T("Retry"), Retry) { Detail = raw };

        return null;
    }
}
