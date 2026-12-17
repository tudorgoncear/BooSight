using System.IO;
using System.Text.RegularExpressions;
using Boo.Workspace.Lsp;

namespace Boo.Workspace;

public static class ProjectCheck
{
    private static readonly Regex Dotnet = new(
        @"^(?<file>.+?)\((?<line>\d+),(?<col>\d+)(?:,\d+,\d+)?\)\s*:\s*(?<level>error|warning|advertencia|aviso)\s+(?<code>[\w-]+)\s*:\s*(?<msg>.*?)(?:\s+\[.+?proj\])?$", RegexOptions.IgnoreCase);
    private static readonly Regex Native = new(
        @"^(?<file>.+?):(?<line>\d+):(?<col>\d+):\s*(?<level>fatal error|error|warning|advertencia|aviso):\s*(?<msg>.+)$", RegexOptions.IgnoreCase);

    public static (string File, LspDiagnostic Item)? Parse(string line, string dir)
    {
        var match = Dotnet.Match(line.Trim());
        if (!match.Success) match = Native.Match(line.Trim());
        if (!match.Success || !int.TryParse(match.Groups["line"].Value, out var row)
            || !int.TryParse(match.Groups["col"].Value, out var col)) return null;
        row = Math.Max(0, row - 1);
        col = Math.Max(0, col - 1);
        var file = Path.GetFullPath(match.Groups["file"].Value, dir);
        var code = match.Groups["code"].Value;
        return (file, new LspDiagnostic(new(row, col, row, col + 1),
            match.Groups["level"].Value.Contains("error", StringComparison.OrdinalIgnoreCase) ? 1 : 2,
            match.Groups["msg"].Value, code.Length > 0 ? ".NET" : "C/C++", code.Length > 0 ? code : null));
    }

    private static string OutDirFor(string target)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(target.ToLowerInvariant())))[..12];
        return Path.Combine(Services.AppPaths.In("comprobar"), hash) + Path.DirectorySeparatorChar;
    }

    /// <summary>The compiler only gives the starting column: the whole word is underlined («ShipmentLoadDto», not the «E»).</summary>
    private static List<(string File, LspDiagnostic Item)> WidenToWord(List<(string File, LspDiagnostic Item)> items)
    {
        var files = new Dictionary<string, string[]?>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < items.Count; i++)
        {
            var (file, d) = items[i];
            if (!files.TryGetValue(file, out var text))
            {
                try { text = File.Exists(file) && new FileInfo(file).Length < 2_000_000 ? File.ReadAllLines(file) : null; } catch { text = null; }
                files[file] = text;
            }
            if (text is null || d.Range.StartLine >= text.Length) continue;
            var line = text[d.Range.StartLine];
            int s = d.Range.StartChar, e = s;
            while (e < line.Length && (char.IsLetterOrDigit(line[e]) || line[e] == '_')) e++;
            if (e > s + 1) items[i] = (file, d with { Range = d.Range with { EndChar = e } });
        }
        return items;
    }

    public static string? Target(string? active, string root)
    {
        if (active != null && Path.GetExtension(active).ToLowerInvariant() is ".cpp" or ".cc" or ".cxx" or ".c") return active;
        for (var dir = new DirectoryInfo(active == null ? root : Path.GetDirectoryName(active)!); dir != null; dir = dir.Parent)
        {
            var projects = dir.GetFiles("*.*proj").Where(f => f.Extension.ToLowerInvariant() is ".csproj" or ".fsproj" or ".vbproj").ToArray();
            if (projects.Length == 1) return projects[0].FullName;
            if (projects.Any(f => f.FullName == active)) return active;
            var solutions = dir.GetFiles("*.sln*").Where(f => f.Extension.ToLowerInvariant() is ".sln" or ".slnx").ToArray();
            if (solutions.Length == 1) return solutions[0].FullName;
            if (dir.FullName.Equals(Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase)) break;
        }
        return null;
    }

    /// <summary>
    /// Builds (or, in C/C++, only checks) and returns the errors and warnings with their file and line. .NET builds go to
    /// a BooSight folder (not bin): that way it doesn't clash with the application if you have it open, or change what's in bin.
    /// </summary>
    public static async Task<(int Exit, string Detail, List<(string File, LspDiagnostic Item)> Items)> RunAsync(string target, CancellationToken token)
    {
        string dir = Path.GetDirectoryName(target)!;
        var ext = Path.GetExtension(target).ToLowerInvariant();
        bool native = ext is ".cpp" or ".cc" or ".cxx" or ".c";
        string exe = native ? (ext == ".c" ? "gcc" : "g++") : "dotnet";
        string[] args = native ? ["-fsyntax-only", "-Wall", "-fdiagnostics-color=never", target]
            : ["build", target, "--no-restore", "--nologo", "-v:q", "-clp:NoSummary", "-p:OutDir=" + OutDirFor(target)];
        var lines = new List<string>();
        var (exit, stderr) = await Ai.ProcessRunner.RunAsync(exe, args, dir, "", lines.Add, token);
        token.ThrowIfCancellationRequested();
        lines.AddRange(stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        var items = WidenToWord(lines.Select(line => Parse(line, dir)).OfType<(string File, LspDiagnostic Item)>().Distinct().ToList());
        var detail = lines.FirstOrDefault(l => l.Contains("error", StringComparison.OrdinalIgnoreCase))
            ?? lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? Loc.F("Exit code {0}", exit);
        return (exit, detail, items);
    }
}

