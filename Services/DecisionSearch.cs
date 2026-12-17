using System.Globalization;
using System.Text;
using Boo.Models;

namespace Boo.Services;

/// <summary>
/// Full-text search over decisions (not conversations): by title, concepts, files, what was decided and the
/// why. Ignores accents and case, and matches word starts («pagin» finds «pagination»). Returns few,
/// summarised results, so querying the history stays cheap even with thousands.
/// </summary>
public static class DecisionSearch
{
    public sealed record Hit(Explanation Item, double Score, int Matched = 0);

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "el", "la", "los", "las", "un", "una", "unos", "unas", "de", "del", "al", "a", "en", "y", "o", "u", "que", "por", "para",
        "con", "sin", "se", "su", "sus", "es", "lo", "le", "les", "como", "mas", "pero", "si", "no", "ya", "muy", "este", "esta",
        "esto", "ese", "esa", "eso", "entre", "sobre", "cuando", "donde", "porque", "the", "and", "for", "with", "from", "to", "of",
        "in", "on", "is", "it", "by", "an", "or", "as", "at",
    };

    public static IReadOnlyList<Hit> Search(IEnumerable<Explanation> items, string query, int limit)
    {
        var terms = Words(query).Where(t => !StopWords.Contains(t)).Distinct().ToList();
        if (terms.Count == 0) return [];

        var hits = new List<Hit>();
        foreach (var e in items)
        {
            // Each field with its weight: what best says what a decision is about, first.
            var fields = new (string Text, double Weight)[]
            {
                (e.Title, 5), (string.Join(' ', e.Concepts), 3), (string.Join(' ', e.Files), 3),
                (e.Category + " " + e.Layer, 2), (e.Decision, 2),
                (e.Reasoning, 1), (e.Context ?? "", 1), (e.Alternatives ?? "", 0.7), (e.Tradeoffs ?? "", 0.7),
            };
            var words = fields.Where(f => f.Text.Length > 0).Select(f => (Words: Words(f.Text), f.Weight)).ToArray(); // once per decision
            double score = 0;
            int matched = 0;
            foreach (var term in terms)
            {
                double best = 0;
                foreach (var (list, weight) in words)
                {
                    int n = Count(list, term);
                    if (n > 0) best += weight * (1 + Math.Log(n));
                }
                if (best > 0) { matched++; score += best; }
            }
            if (matched == 0) continue;
            score *= (double)matched / terms.Count;                  // those with all the words, on top
            if (matched == terms.Count && terms.Count > 1) score *= 1.5;
            score *= 1 + 0.15 / (1 + (DateTimeOffset.Now - e.CreatedAt).TotalDays / 30); // on a tie, the most recent
            hits.Add(new Hit(e, score, matched));
        }
        // If any has all the words, those with only some are noise («data» in «real data»).
        if (terms.Count > 1 && hits.Any(h => h.Matched == terms.Count)) hits.RemoveAll(h => h.Matched < terms.Count);
        return hits.OrderByDescending(h => h.Score).Take(limit).ToList();
    }

    /// <summary>One line per decision: date, layer and category, title, id and a short summary of what was decided.</summary>
    public static string Format(IReadOnlyList<Hit> hits, string query)
    {
        if (hits.Count == 0) return Loc.F("No decisions about “{0}”.", query);
        var sb = new StringBuilder(Loc.F("{0} decision(s) about “{1}” (most relevant first). To see one in full: get_decision(id).\n", hits.Count, query));
        foreach (var h in hits)
        {
            var e = h.Item;
            sb.Append($"\n- [{e.CreatedAt:yyyy-MM-dd}] ({e.Layer} · {e.Category}) {e.Title} — id {e.Id}");
            if (e.Project.Length > 0) sb.Append($" · {e.Project}");
            sb.Append($"\n  {Cut(e.Decision.Length > 0 ? e.Decision : e.Reasoning, 180)}");
            if (e.Files.Count > 0) sb.Append($"\n  {Loc.T("Files")}: {string.Join(", ", e.Files.Take(4))}{(e.Files.Count > 4 ? "…" : "")}");
        }
        return sb.ToString();
    }

    /// <summary>The whole decision (for get_decision).</summary>
    public static string Full(Explanation e)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[{e.CreatedAt:yyyy-MM-dd HH:mm}] {e.Title} — id {e.Id} · {e.Project} · {e.Layer} · {e.Category}{(e.Agent.Length > 0 ? " · " + e.Agent : "")}");
        void Add(string label, string? text) { if (!string.IsNullOrWhiteSpace(text)) sb.AppendLine().AppendLine(label + ":").AppendLine(text.Trim()); }
        Add(Loc.T("Context"), e.Context);
        Add(Loc.T("Decision"), e.Decision);
        Add(Loc.T("Why"), e.Reasoning);
        Add(Loc.T("Alternatives ruled out"), e.Alternatives);
        Add(Loc.T("Consequences"), e.Tradeoffs);
        if (e.Files.Count > 0) Add(Loc.T("Files"), string.Join("\n", e.Files));
        if (e.Lines.Count > 0) Add(Loc.T("Lines"), string.Join("\n", e.Lines));
        foreach (var q in e.Questions.Where(q => q.Answer is not null))
            Add(Loc.F("Developer's question: {0}", q.Text), q.Answer);
        return sb.ToString();
    }

    private static int Count(List<string> words, string term)
    {
        int n = 0;
        foreach (var w in words)
            if (w == term || (term.Length >= 4 && w.StartsWith(term, StringComparison.Ordinal))) n++;
        return n;
    }

    /// <summary>Lowercase words without accents; paths are split by folders and dots.</summary>
    private static List<string> Words(string text)
    {
        var plain = new StringBuilder(text.Length);
        foreach (var c in text.ToLowerInvariant().Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) plain.Append(c);
        var list = new List<string>();
        var word = new StringBuilder();
        foreach (var c in plain.ToString())
        {
            if (char.IsLetterOrDigit(c)) { word.Append(c); continue; }
            if (word.Length >= 2) list.Add(word.ToString());
            word.Clear();
        }
        if (word.Length >= 2) list.Add(word.ToString());
        return list;
    }

    private static string Cut(string s, int n)
    {
        s = s.ReplaceLineEndings(" ").Trim();
        return s.Length > n ? s[..(n - 1)] + Loc.T("…") : s;
    }
}
