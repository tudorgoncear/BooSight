using System.Collections.Concurrent;
using System.IO;
using System.Text.RegularExpressions;

namespace Boo.Workspace.Completion;

/// <summary>
/// Basic autocompletion: the names (identifiers) already used in the project, per language family.
/// Indexed in the background the first time it's needed; nothing needs installing.
/// </summary>
public sealed partial class ProjectWords(string root)
{
    private const int MaxFiles = 3000;
    private const long MaxFileBytes = 300_000;
    private const int MaxWords = 30_000;

    private readonly ConcurrentDictionary<string, Task<HashSet<string>>> _byFamily = new();

    /// <summary>Project names for that family. If indexing is still running, returns whatever there is (or nothing).</summary>
    public IReadOnlyCollection<string> Get(LanguageInfo lang)
    {
        var task = _byFamily.GetOrAdd(lang.Family, _ => Task.Run(() => Build(lang.Family)));
        return task.IsCompletedSuccessfully ? task.Result : [];
    }

    /// <summary>Names from a text (the open document, which may have unsaved content).</summary>
    public static IEnumerable<string> FromText(string text) =>
        Identifier().Matches(text).Select(m => m.Value).Distinct(StringComparer.Ordinal);

    private HashSet<string> Build(string family)
    {
        var exts = Languages.All.Where(l => l.Family == family).SelectMany(l => l.Extensions).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var words = new HashSet<string>(StringComparer.Ordinal);
        int files = 0;
        foreach (var f in ProjectFiles.Enumerate(root))
        {
            if (!exts.Contains(Path.GetExtension(f))) continue;
            try
            {
                if (new FileInfo(f).Length > MaxFileBytes) continue;
                foreach (Match m in Identifier().Matches(File.ReadAllText(f)))
                {
                    words.Add(m.Value);
                    if (words.Count >= MaxWords) return words;
                }
            }
            catch (IOException) { /* bloqueado: se salta */ }
            if (++files >= MaxFiles) break;
        }
        return words;
    }

    [GeneratedRegex(@"(?<![\w$@])[A-Za-z_$@][A-Za-z0-9_$]{2,}(?![\w])")]
    private static partial Regex Identifier();
}
