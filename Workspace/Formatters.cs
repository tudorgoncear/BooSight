using System.Diagnostics;
using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Boo.Ai;

namespace Boo.Workspace;

/// <summary>
/// Formatting with each language's tools, if installed: Prettier (web, JSON, Markdown, YAML), ruff or
/// black (Python), gofmt, rustfmt, terraform fmt and dotnet format (C# and VB). XML (.csproj, .props…) is formatted here.
/// They all take the text through input and return the result, without touching the file (except dotnet format, which
/// works on the saved file).
/// </summary>
public static class Formatters
{
    public sealed record Result(string? Text, string? Tool, string? Error, string? Missing);

    private static readonly HashSet<string> PrettierExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".js", ".jsx", ".mjs", ".cjs", ".ts", ".tsx", ".mts", ".cts", ".css", ".scss", ".less", ".html", ".htm", ".vue", ".svelte",
        ".json", ".jsonc", ".md", ".markdown", ".yaml", ".yml", ".graphql", ".gql", ".hbs",
    };

    /// <summary>Is there a tool meant for this file? (even if not installed)</summary>
    public static bool Knows(string path) => Path.GetExtension(path).ToLowerInvariant() is var e &&
        (PrettierExts.Contains(e) || e is ".py" or ".pyi" or ".go" or ".rs" or ".tf" or ".cs" or ".vb" or ".xml" or ".csproj" or ".fsproj"
            or ".vbproj" or ".props" or ".targets" or ".nuspec");

    /// <summary>The formatted text (Text null if there's no tool or it failed; Missing says what to install).</summary>
    public static async Task<Result> FormatAsync(string path, string text, string root, CancellationToken ct)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var dir = Path.GetDirectoryName(path)!;

        if (ext is ".xml" or ".csproj" or ".fsproj" or ".vbproj" or ".props" or ".targets" or ".nuspec")
            return FormatXml(text);

        if (PrettierExts.Contains(ext))
        {
            if (FindUp(dir, root, Path.Combine("node_modules", ".bin", "prettier.cmd")) is { } local)
                return await RunAsync("Prettier", local, ["--stdin-filepath", path], dir, text, ct);
            if (ProcessRunner.FindOnPath("prettier") is { } global)
                return await RunAsync("Prettier", global, ["--stdin-filepath", path], dir, text, ct);
            return new(null, null, null, Loc.T("Prettier (npm install -g prettier, or npm install -D prettier in the project)"));
        }

        switch (ext)
        {
            case ".py" or ".pyi":
                foreach (var venv in new[] { ".venv", "venv", "env" })
                {
                    if (FindUp(dir, root, Path.Combine(venv, "Scripts", "ruff.exe")) is { } r) return await RunAsync("ruff", r, ["format", "--stdin-filename", path, "-"], dir, text, ct);
                    if (FindUp(dir, root, Path.Combine(venv, "Scripts", "black.exe")) is { } b) return await RunAsync("black", b, ["-q", "--stdin-filename", path, "-"], dir, text, ct);
                }
                if (ProcessRunner.FindOnPath("ruff") is { } ruff) return await RunAsync("ruff", ruff, ["format", "--stdin-filename", path, "-"], dir, text, ct);
                if (ProcessRunner.FindOnPath("black") is { } black) return await RunAsync("black", black, ["-q", "--stdin-filename", path, "-"], dir, text, ct);
                return new(null, null, null, Loc.T("ruff or black (pip install ruff)"));
            case ".go":
                return ProcessRunner.FindOnPath("gofmt") is { } gofmt
                    ? await RunAsync("gofmt", gofmt, [], dir, text, ct)
                    : new(null, null, null, Loc.T("Go (gofmt comes with Go: go.dev/dl)"));
            case ".rs":
                return ProcessRunner.FindOnPath("rustfmt") is { } rustfmt
                    ? await RunAsync("rustfmt", rustfmt, ["--edition", "2021"], dir, text, ct)
                    : new(null, null, null, Loc.T("rustfmt (rustup component add rustfmt)"));
            case ".tf":
                return ProcessRunner.FindOnPath("terraform") is { } tf
                    ? await RunAsync("terraform fmt", tf, ["fmt", "-"], dir, text, ct)
                    : new(null, null, null, Loc.T("Terraform"));
            case ".cs" or ".vb":
                return await DotnetFormatAsync(path, text, root, ct);
        }
        return new(null, null, null, null);
    }

    /// <summary>A tool inside the project (node_modules, .venv). Never in restricted mode: it would be the project's code.</summary>
    private static string? FindUp(string dir, string root, string relative)
    {
        if (!Services.ProjectTrust.IsTrusted(root)) return null;
        var d = new DirectoryInfo(dir);
        for (int i = 0; d is not null && i < 12; i++, d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, relative);
            if (File.Exists(candidate)) return candidate;
            if (string.Equals(d.FullName.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) break;
        }
        return null;
    }

    private static async Task<Result> RunAsync(string tool, string exe, string[] args, string dir, string input, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false), StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PATH"] = ProcessRunner.FreshPath();
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return new(null, tool, Loc.F("Couldn't start {0}.", tool), null);
            using var reg = ct.Register(() => { try { p.Kill(entireProcessTree: true); } catch { } });
            var outTask = p.StandardOutput.ReadToEndAsync(ct);
            var errTask = p.StandardError.ReadToEndAsync(ct);
            await p.StandardInput.WriteAsync(input);
            p.StandardInput.Close();
            await p.WaitForExitAsync(ct);
            var output = await outTask;
            var err = await errTask;
            if (p.ExitCode != 0 || output.Length == 0 && input.Trim().Length > 0)
                return new(null, tool, (err.Length > 0 ? err : output).Trim() is { Length: > 0 } msg ? msg.Split('\n')[0] : Loc.F("{0} couldn't format this file.", tool), null);
            return new(output, tool, null, null);
        }
        catch (OperationCanceledException) { return new(null, tool, Loc.F("{0} took too long.", tool), null); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return new(null, tool, ex.Message, null);
        }
    }

    /// <summary>
    /// C# and VB: «dotnet format whitespace» with the file's project. It works on the file, so it's saved first
    /// (the current text), formatted and whatever results is returned.
    /// </summary>
    private static async Task<Result> DotnetFormatAsync(string path, string text, string root, CancellationToken ct)
    {
        if (ProcessRunner.FindOnPath("dotnet") is not { } dotnet) return new(null, null, null, Loc.T("the .NET SDK"));
        var proj = FindProject(Path.GetDirectoryName(path)!, root);
        if (proj is null) return new(null, "dotnet format", Loc.T("There's no .csproj above this file."), null);
        var original = await File.ReadAllTextAsync(path, ct);
        Encoding enc = new UTF8Encoding(File.ReadAllBytes(path).AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
        await File.WriteAllTextAsync(path, text, enc, ct);
        var rel = Path.GetRelativePath(Path.GetDirectoryName(proj)!, path);
        var r = await RunAsync("dotnet format", dotnet, ["format", "whitespace", proj, "--include", rel, "--verbosity", "quiet"], Path.GetDirectoryName(proj)!, "", ct);
        // dotnet format writes nothing to the output: what counts is how the file ended up.
        if (r.Error is not null) { await File.WriteAllTextAsync(path, original, enc, ct); return r; }
        return new(await File.ReadAllTextAsync(path, ct), "dotnet format", null, null);
    }

    private static string? FindProject(string dir, string root)
    {
        var d = new DirectoryInfo(dir);
        for (int i = 0; d is not null && i < 12; i++, d = d.Parent)
        {
            var proj = d.EnumerateFiles("*.csproj").Concat(d.EnumerateFiles("*.vbproj")).FirstOrDefault();
            if (proj is not null) return proj.FullName;
            if (string.Equals(d.FullName.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) break;
        }
        return null;
    }

    private static Result FormatXml(string text)
    {
        try
        {
            var doc = XDocument.Parse(text, LoadOptions.None);
            var sb = new StringBuilder();
            var settings = new XmlWriterSettings
            {
                Indent = true, IndentChars = "  ", OmitXmlDeclaration = doc.Declaration is null, NewLineChars = text.Contains("\r\n") ? "\r\n" : "\n",
                Encoding = new UTF8Encoding(false),
            };
            using (var w = XmlWriter.Create(sb, settings)) doc.Save(w);
            var result = sb.ToString();
            // XmlWriter writes utf-16 in the declaration when going to a StringBuilder: the original one is kept.
            if (doc.Declaration is { } decl) result = result.Replace(result[..(result.IndexOf("?>", StringComparison.Ordinal) + 2)], decl.ToString());
            return new(result + settings.NewLineChars, "XML", null, null);
        }
        catch (XmlException ex) { return new(null, "XML", Loc.F("The XML has an error (line {0}): it can't be formatted.", ex.LineNumber), null); }
    }
}
