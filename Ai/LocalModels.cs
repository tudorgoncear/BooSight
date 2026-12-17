using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Boo.Ai;

/// <summary>What matters about the PC to pick a local model: the GPU with the most memory, the RAM and the CPU.</summary>
public sealed record PcInfo(string? Gpu, double VramGB, double RamGB, int Cores)
{
    /// <summary>Is there a GPU fit for AI? (integrated ones and Windows' «basic» adapter aren't).</summary>
    public bool HasGpu => VramGB >= 3;
}

/// <summary>A catalogue model (Assets/modelos.json, or its copy at boosight.com/modelos.json).</summary>
public sealed record LocalModel(string Id, string Name, string Maker, double DownloadGB, double MemoryGB, int Quality, bool Tools, bool Moe,
                                string DescriptionEs, string DescriptionEn)
{
    public string Description => Loc.IsEnglish ? DescriptionEn : DescriptionEs;
}

/// <summary>How a model would run on this PC.</summary>
public enum ModelFit { Fast, Ok, Slow, NoFit }

/// <summary>
/// Models to use BooSight without a subscription: looks at the PC, recommends from the catalogue what will run well and installs it with
/// Ollama (which it also installs, if missing). Models are stored wherever OLLAMA_MODELS says: the drive can be changed.
/// </summary>
public static class LocalModels
{
    public const string CatalogUrl = "https://boosight.com/modelos.json";
    private const string Ollama = "http://localhost:11434";
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    // ───── The PC ─────

    public static PcInfo ScanPc()
    {
        // GPU memory, from the driver's registry: WMI (AdapterRAM) caps at 4 GB.
        string? gpu = null;
        double vram = 0;
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            foreach (var sub in cls?.GetSubKeyNames().Where(n => n.All(char.IsDigit)) ?? [])
            {
                using var k = cls!.OpenSubKey(sub);
                var bytes = k?.GetValue("HardwareInformation.qwMemorySize") switch
                {
                    long l => l,
                    byte[] b when b.Length >= 8 => BitConverter.ToInt64(b, 0),
                    int i => (uint)i,
                    byte[] b when b.Length >= 4 => BitConverter.ToUInt32(b, 0),
                    _ => 0L,
                };
                var gb = bytes / 1024.0 / 1024 / 1024;
                if (gb > vram) { vram = gb; gpu = k?.GetValue("DriverDesc") as string; }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }

        var mem = new MemoryStatus { Length = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MemoryStatus>() };
        double ram = GlobalMemoryStatusEx(ref mem) ? mem.TotalPhys / 1024.0 / 1024 / 1024 : 8;
        return new PcInfo(gpu, Math.Round(vram, 1), Math.Round(ram), Environment.ProcessorCount);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    // ───── The catalogue ─────

    /// <summary>The one at boosight.com (updates without a new release); offline, the last downloaded one or the built-in one.</summary>
    public static async Task<IReadOnlyList<LocalModel>> CatalogAsync()
    {
        var cache = Services.AppPaths.In("modelos.json");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var json = await Http.GetStringAsync(CatalogUrl, cts.Token);
            var parsed = Parse(json);
            if (parsed.Count > 0) { File.WriteAllText(cache, json); return parsed; }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException) { }
        try { if (File.Exists(cache) && Parse(File.ReadAllText(cache)) is { Count: > 0 } cached) return cached; }
        catch (Exception ex) when (ex is JsonException or IOException) { }
        using var s = typeof(LocalModels).Assembly.GetManifestResourceStream("BooSight.modelos.json")!;
        return Parse(new StreamReader(s).ReadToEnd());
    }

    private static List<LocalModel> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<LocalModel>();
        foreach (var m in doc.RootElement.GetProperty("modelos").EnumerateArray())
        {
            string S(string n) => m.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            double D(string n) => m.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
            bool B(string n) => m.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
            if (S("id").Length == 0) continue;
            list.Add(new LocalModel(S("id"), S("nombre"), S("de"), D("descargaGB"), D("memoriaGB"), (int)D("calidad"), B("herramientas"), B("moe"), S("es"), S("en")));
        }
        return list;
    }

    // ───── What runs well on this PC ─────

    public static ModelFit Fit(LocalModel m, PcInfo pc)
    {
        if (pc.HasGpu && m.MemoryGB <= pc.VramGB * 0.92) return ModelFit.Fast;            // fully on the GPU
        double spare = pc.RamGB * 0.55;                                                     // what can be used of the RAM without choking the PC
        double room = (pc.HasGpu ? pc.VramGB : 0) + spare;
        if (m.MemoryGB > room) return ModelFit.NoFit;
        if (m.Moe || (pc.HasGpu && m.MemoryGB <= pc.VramGB * 1.25)) return ModelFit.Ok;  // almost all on the GPU, or among the light ones to run
        return !pc.HasGpu && m.MemoryGB <= 4 ? ModelFit.Ok : ModelFit.Slow;               // without a GPU, only the small ones run smoothly
    }

    /// <summary>
    /// Three suggestions: one with room to spare (fast), the balanced one (the best that runs smoothly) and one at the limit (better, but
    /// slow). No repeats and only models that can use tools. A very tight PC may get fewer than three.
    /// </summary>
    public static (LocalModel? Light, LocalModel? Balanced, LocalModel? Max) Recommend(IReadOnlyList<LocalModel> catalog, PcInfo pc)
    {
        var usable = catalog.Where(m => m.Tools).DistinctBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToList();
        LocalModel? Best(IEnumerable<LocalModel> xs) => xs.OrderByDescending(m => m.Quality).ThenBy(m => m.MemoryGB).FirstOrDefault();

        // Balanced: the best that fits entirely on the GPU (really fast); if none fits, the best that runs smoothly.
        var balanced = Best(usable.Where(m => Fit(m, pc) == ModelFit.Fast)) ?? Best(usable.Where(m => Fit(m, pc) == ModelFit.Ok));
        // Room to spare: leaves half of the GPU (or RAM) free, so it runs fast and the PC stays responsive.
        double lightBudget = pc.HasGpu ? pc.VramGB * 0.55 : pc.RamGB * 0.2;
        var light = Best(usable.Where(m => m.MemoryGB <= lightBudget && m != balanced && (balanced is null || m.Quality < balanced.Quality || m.MemoryGB < balanced.MemoryGB * 0.7)));
        if (balanced is null) (balanced, light) = (light, null); // nothing runs smoothly: the light one becomes the main suggestion
        var max = Best(usable.Where(m => Fit(m, pc) != ModelFit.NoFit && m != balanced && m != light && (balanced is null || m.Quality > balanced.Quality)));
        return (light, balanced, max);
    }

    // ───── Ollama ─────

    /// <summary>Where Ollama stores models: OLLAMA_MODELS or, if unset, ~/.ollama/models.</summary>
    public static string ModelsDir =>
        Environment.GetEnvironmentVariable("OLLAMA_MODELS") is { Length: > 0 } p ? p
        : Environment.GetEnvironmentVariable("OLLAMA_MODELS", EnvironmentVariableTarget.User) is { Length: > 0 } u ? u
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ollama", "models");

    /// <summary>Free space (GB) on that folder's drive.</summary>
    public static double FreeGB(string dir)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace / 1024.0 / 1024 / 1024; }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>The other drive with the most room (to suggest it if the current one is too small). Null if there's no better one.</summary>
    public static (string Dir, double FreeGB)? RoomierDrive(string current)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(current));
        var best = DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.Fixed && d.IsReady && !string.Equals(d.RootDirectory.FullName, root, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => d.AvailableFreeSpace).FirstOrDefault();
        return best is null ? null : (Path.Combine(best.RootDirectory.FullName, "Ollama", "models"), best.AvailableFreeSpace / 1024.0 / 1024 / 1024);
    }

    /// <summary>
    /// Changes where models are downloaded (your user's OLLAMA_MODELS) and restarts Ollama so it uses it.
    /// Already downloaded models stay where they were.
    /// </summary>
    public static async Task SetModelsDirAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable("OLLAMA_MODELS", dir, EnvironmentVariableTarget.User);
        Environment.SetEnvironmentVariable("OLLAMA_MODELS", dir); // processes BooSight starts already carry it
        if (!await Services.Doctor.OllamaUpAsync()) return;
        foreach (var name in new[] { "ollama app", "ollama" })
            foreach (var p in System.Diagnostics.Process.GetProcessesByName(name))
                try { p.Kill(entireProcessTree: true); p.WaitForExit(3000); } catch { /* ya cerrado */ }
        await Services.Doctor.StartOllamaAsync(new Progress<string>());
    }

    public static bool OllamaInstalled => Services.Doctor.OllamaExe() is not null;

    /// <summary>Installs Ollama with winget, in a visible terminal window (like the agents).</summary>
    public static Task InstallOllamaAsync() => AgentInstaller.RunInTerminalAsync(Loc.T("Install Ollama"),
        "winget install -e --id Ollama.Ollama --accept-source-agreements --accept-package-agreements");

    /// <summary>The models Ollama already has (empty if it isn't running).</summary>
    public static async Task<HashSet<string>> InstalledAsync()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!await Services.Doctor.OllamaUpAsync()) return set;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var doc = JsonDocument.Parse(await Http.GetStringAsync(Ollama + "/api/tags", cts.Token));
            foreach (var m in doc.RootElement.GetProperty("models").EnumerateArray())
                if (m.GetProperty("name").GetString() is { } n) { set.Add(n); if (n.EndsWith(":latest")) set.Add(n[..^7]); }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException) { }
        return set;
    }

    /// <summary>Downloads a model with Ollama. <paramref name="progress"/>: (downloaded, total) in bytes. Returns an error, or null.</summary>
    public static async Task<string?> PullAsync(string id, IProgress<(long Done, long Total)> progress, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Ollama + "/api/pull")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { model = id, stream = true }), Encoding.UTF8, "application/json"),
            };
            using var reply = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!reply.IsSuccessStatusCode) return Loc.F("Ollama couldn't download it ({0}).", (int)reply.StatusCode);
            using var reader = new StreamReader(await reply.Content.ReadAsStreamAsync(ct));
            var layers = new Dictionary<string, (long Done, long Total)>();
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (line.Length == 0) continue;
                using var doc = JsonDocument.Parse(line);
                var r = doc.RootElement;
                if (r.TryGetProperty("error", out var err)) return Loc.F("Ollama: {0}", err.GetString());
                if (r.TryGetProperty("digest", out var dg) && r.TryGetProperty("total", out var t))
                {
                    layers[dg.GetString()!] = (r.TryGetProperty("completed", out var c) ? c.GetInt64() : 0, t.GetInt64());
                    progress.Report((layers.Values.Sum(x => x.Done), layers.Values.Sum(x => x.Total)));
                }
                if (r.TryGetProperty("status", out var st) && st.GetString() == "success") return null;
            }
            return null;
        }
        catch (OperationCanceledException) { return Loc.T("Download cancelled."); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            Services.BooLog.Error("download a model with Ollama", ex);
            return Loc.T("The download was cut off. Press Install again: it picks up where it left off.");
        }
    }
}
