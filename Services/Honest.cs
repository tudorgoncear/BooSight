using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;

namespace Boo.Services;

/// <summary>
/// Progress that tells the truth: how much out of how much, in the usual units and in the interface language
/// («downloading Mermaid, 1.2 of 3.1 MB»). If the total isn't known no percentage is made up: say what's done so far
/// and how long it's taken («312 packages · 84 MB · 0:42»).
/// </summary>
public static class Honest
{
    private static CultureInfo Es => Loc.Culture; // numbers formatted in the interface language

    /// <summary>«850 KB», «12 MB», «1.2 GB».</summary>
    public static string Size(long bytes) => bytes switch
    {
        < 1024 * 1024 => $"{Math.Max(1, bytes / 1024)} KB",
        < 100L * 1024 * 1024 => (bytes / 1048576d).ToString(bytes < 10L * 1048576 ? "0.0" : "0", Es) + " MB",
        < 1024L * 1024 * 1024 => $"{bytes / 1048576} MB",
        _ => (bytes / 1073741824d).ToString("0.0", Es) + " GB",
    };

    /// <summary>«1.2 of 3 GB»: the total's unit for both figures (readable at a glance).</summary>
    public static string Of(long done, long total)
    {
        var (div, unit, fmt) = total switch
        {
            >= 1073741824 => (1073741824d, "GB", "0.0"),
            >= 10L * 1048576 => (1048576d, "MB", "0"),
            >= 1048576 => (1048576d, "MB", "0.0"),
            _ => (1024d, "KB", "0"),
        };
        string N(long v) => (v / div).ToString(fmt, Es).Replace(",0", "");
        return $"{N(Math.Min(done, total))} de {N(total)} {unit}";
    }

    /// <summary>«0:42», «3:05», «1:02:10».</summary>
    public static string Elapsed(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    /// <summary>
    /// Downloads to a file counting the real bytes. <paramref name="report"/> receives what's downloaded and the total
    /// (null if the server doesn't say), a few times per second. It writes to a .part and renames at the end:
    /// a cut-off download doesn't leave a half file that looks fine.
    /// </summary>
    public static async Task DownloadAsync(HttpClient http, string url, string file, Action<long, long?> report, CancellationToken ct = default)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;
        var part = file + ".part";
        await using (var source = await response.Content.ReadAsStreamAsync(ct))
        await using (var target = File.Create(part))
        {
            var buffer = new byte[81920];
            long done = 0;
            var clock = Stopwatch.StartNew();
            report(0, total);
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (clock.ElapsedMilliseconds >= 150) { report(done, total); clock.Restart(); }
            }
            report(done, total ?? done);
        }
        File.Move(part, file, overwrite: true);
    }

    /// <summary>
    /// For things that don't report progress (npm install, package restore…): watches a folder grow and reports it.
    /// Returns when <paramref name="ct"/> is cancelled.
    /// </summary>
    public static async Task WatchFolderAsync(string folder, Action<int, long, TimeSpan> report, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested)
        {
            var (items, bytes) = await Task.Run(() => Count(folder), CancellationToken.None);
            report(items, bytes, clock.Elapsed);
            try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Packages (top-level folders, and @scope ones) and bytes of a folder like node_modules.</summary>
    private static (int Items, long Bytes) Count(string folder)
    {
        if (!Directory.Exists(folder)) return (0, 0);
        int items = 0;
        long bytes = 0;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(folder))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith('.')) continue;
                items += name.StartsWith('@') ? Directory.EnumerateDirectories(dir).Count() : 1;
            }
            foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                bytes += f.Length;
        }
        catch { /* se está escribiendo mientras se cuenta: vale lo contado */ }
        return (items, bytes);
    }
}
