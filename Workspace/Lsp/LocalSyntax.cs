using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Xml;
using Microsoft.AspNetCore.Razor.Language;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Boo.Workspace.Lsp;

/// <summary>Only analyses text. Doesn't load projects or run code from the open folder.</summary>
internal static class LocalSyntax
{
    internal static bool Supports(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".cs" or ".csx" or ".razor" or ".cshtml" or ".json" or ".jsonc" or
        ".xml" or ".xaml" or ".axaml" or ".csproj" or ".fsproj" or ".vbproj" or ".props" or ".targets";

    private static readonly Lazy<RazorProjectEngine> Razor = new(() =>
        RazorProjectEngine.Create(RazorConfiguration.Default, RazorProjectFileSystem.Create(AppContext.BaseDirectory),
            builder => builder.RegisterExtensions()));

    // The .NET 10 SDK exposes the processed document, but keeps this access to the generated C# internal.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetRequiredCSharpDocument")]
    private static extern RazorCSharpDocument GetGenerated(RazorCodeDocument document);

    internal static List<LspDiagnostic> Analyze(string path, string text, CancellationToken token)
    {
        var result = new List<LspDiagnostic>();
        if (text.Length > 2_000_000) return result;
        var source = SourceText.From(text, Encoding.UTF8);
        var ext = Path.GetExtension(path).ToLowerInvariant();
        void Add(int offset, int length, string message, string code)
        {
            if (result.Count >= 100) return;
            int start = Math.Clamp(offset, 0, text.Length);
            int end = start + Math.Clamp(length, 0, text.Length - start);
            // Missing symbols have zero length. Mark the character before the end of the line.
            if (start == end && start > 0 && (start == text.Length || text[start] is '\r' or '\n')) start--;
            var a = source.Lines.GetLinePosition(start);
            var b = source.Lines.GetLinePosition(end);
            result.Add(new(new(a.Line, a.Character, b.Line, b.Character), 1, message, Loc.T("Syntax"), code));
        }

        if (ext is ".json" or ".jsonc")
        {
            bool relaxed = ext == ".jsonc" || Path.GetFileName(path).Equals("tsconfig.json", StringComparison.OrdinalIgnoreCase);
            try
            {
                using var json = JsonDocument.Parse(text, new JsonDocumentOptions
                {
                    AllowTrailingCommas = relaxed,
                    CommentHandling = relaxed ? JsonCommentHandling.Skip : JsonCommentHandling.Disallow,
                    MaxDepth = 1024
                });
            }
            catch (JsonException ex)
            {
                var line = source.Lines[Math.Clamp((int)(ex.LineNumber ?? 0), 0, source.Lines.Count - 1)];
                var bytes = Encoding.UTF8.GetBytes(line.ToString());
                int col = Encoding.UTF8.GetCharCount(bytes, 0, Math.Clamp((int)(ex.BytePositionInLine ?? 0), 0, bytes.Length));
                Add(line.Start + col, 1, ex.Message.Split(" LineNumber:")[0], "JSON");
            }
        }
        else if (ext is ".cs" or ".csx" or ".razor" or ".cshtml")
        {
            RazorCSharpDocument? generated = null;
            if (ext is ".razor" or ".cshtml")
            {
                var kind = ext == ".cshtml" ? RazorFileKind.Legacy :
                    Path.GetFileName(path).Equals("_Imports.razor", StringComparison.OrdinalIgnoreCase)
                        ? RazorFileKind.ComponentImport : RazorFileKind.Component;
                var input = RazorSourceDocument.Create(text, "/" + Path.GetFileName(path));
                generated = GetGenerated(Razor.Value.Process(input, kind, [], TagHelperCollection.Empty, token));
                foreach (var error in generated.Diagnostics)
                    if (error.Severity == RazorDiagnosticSeverity.Error)
                        Add(error.Span.AbsoluteIndex, error.Span.Length, error.GetMessage(), error.Id);
            }

            var options = ext == ".csx" ? CSharpParseOptions.Default.WithKind(SourceCodeKind.Script) : CSharpParseOptions.Default;
            var tree = CSharpSyntaxTree.ParseText(generated?.Text ?? source, options, path, token);
            foreach (var d in tree.GetDiagnostics(token))
            {
                token.ThrowIfCancellationRequested();
                if (result.Count >= 100) break;
                if (d.Severity != DiagnosticSeverity.Error) continue;
                var span = d.Location.SourceSpan;
                if (generated == null) { Add(span.Start, span.Length, d.GetMessage(), d.Id); continue; }
                // An incomplete explicit expression may point at AddContent's generated closer.
                // It's only remapped if the original fragment ends right before its own ')'.
                int? explicitEnd = null;
                bool mapped = false;
                foreach (var map in generated.SourceMappingsSortedByGenerated)
                {
                    int delta = span.Start - map.GeneratedSpan.AbsoluteIndex;
                    if (delta < 0) break;
                    if (delta > map.GeneratedSpan.Length || delta > map.OriginalSpan.Length)
                    {
                        var original = map.OriginalSpan;
                        int end = original.AbsoluteIndex + original.Length;
                        explicitEnd = d.Id == "CS1525" && span.Length == 0 && original.AbsoluteIndex >= 2 &&
                            end < text.Length && text[end] == ')' && text.AsSpan(original.AbsoluteIndex - 2, 2).SequenceEqual("@(") &&
                            delta - map.GeneratedSpan.Length <= 128 ? end : null;
                        continue;
                    }
                    mapped = true;
                    Add(map.OriginalSpan.AbsoluteIndex + delta, Math.Min(span.Length, map.OriginalSpan.Length - delta), d.GetMessage(), d.Id);
                    break;
                }
                if (!mapped && explicitEnd is int pos) Add(pos, 1, d.GetMessage(), d.Id);
            }
        }
        else
        {
            try
            {
                using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
                    { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
                while (reader.Read()) token.ThrowIfCancellationRequested();
            }
            catch (XmlException ex)
            {
                var line = source.Lines[Math.Clamp(ex.LineNumber - 1, 0, source.Lines.Count - 1)];
                Add(line.Start + Math.Clamp(ex.LinePosition - 1, 0, line.Span.Length), 1, ex.Message, "XML");
            }
        }
        return result;
    }
}

