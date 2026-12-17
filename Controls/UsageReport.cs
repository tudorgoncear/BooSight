using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Boo.Controls;

/// <summary>
/// Presents Claude Code's «/usage» output as a panel for the user:
///   1) weekly limit with a bar and reset date,
///   2) activity over the last 24 h and 7 days in two cards,
///   3) what consumes the most, in a table with both columns (without repeating each tip twice).
/// Claude returns it as plain English text; it's parsed, the fixed parts are translated and anything unrecognised is
/// shown at the end as is, so nothing is lost.
/// </summary>
public static partial class UsageReport
{
    private static CultureInfo Es => Loc.Culture; // numbers formatted in the interface language

    /// <summary>Non-breaking space: the «%» always sticks to its number.</summary>
    private const string Nbsp = " ";

    public static bool Looks(string text) =>
        text.Contains("% used", StringComparison.Ordinal) && Meter().IsMatch(text);

    // ───────────── Data ─────────────

    private sealed record MeterRow(string Label, int Percent, string? Reset);
    private sealed class Period
    {
        public required string Key;          // «24h», «7d»
        public required int Requests;
        public required int Sessions;
        public string? TopSkills;
        public string? TopSubagents;
    }

    private sealed class Parsed
    {
        public bool Subscription;
        public List<MeterRow> Meters { get; } = [];
        public List<Period> Periods { get; } = [];
        // tip → percentage per period, in the order they appear
        public List<(string Tip, Dictionary<string, int> ByPeriod)> Tips { get; } = [];
        public List<string> Unknown { get; } = [];
    }

    private static Parsed Parse(string text)
    {
        var p = new Parsed();
        Period? current = null;
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("You are currently using your subscription", StringComparison.Ordinal)) { p.Subscription = true; continue; }
            if (line.StartsWith("What's contributing", StringComparison.Ordinal) || line.StartsWith("Approximate", StringComparison.Ordinal)) continue;

            if (Meter().Match(line) is { Success: true } m)
            {
                p.Meters.Add(new MeterRow(m.Groups["label"].Value, int.Parse(m.Groups["pct"].Value),
                    m.Groups["reset"].Success ? m.Groups["reset"].Value : null));
                continue;
            }
            if (PeriodLine().Match(line) is { Success: true } pl)
            {
                current = new Period
                {
                    Key = pl.Groups["period"].Value,
                    Requests = int.Parse(pl.Groups["req"].Value, CultureInfo.InvariantCulture),
                    Sessions = int.Parse(pl.Groups["ses"].Value, CultureInfo.InvariantCulture),
                };
                p.Periods.Add(current);
                continue;
            }
            if (current is not null && Contributor().Match(line) is { Success: true } c)
            {
                var tip = c.Groups["text"].Value;
                var row = p.Tips.FirstOrDefault(t => t.Tip == tip);
                if (row.Tip is null) { row = (tip, new Dictionary<string, int>()); p.Tips.Add(row); }
                row.ByPeriod[current.Key] = int.Parse(c.Groups["pct"].Value);
                continue;
            }
            if (current is not null && Top().Match(line) is { Success: true } t)
            {
                if (t.Groups["what"].Value == "skills") current.TopSkills = t.Groups["list"].Value;
                else current.TopSubagents = t.Groups["list"].Value;
                continue;
            }
            p.Unknown.Add(line);
        }
        return p;
    }

    // ───────────── Presentation ─────────────

    public static IEnumerable<System.Windows.Documents.Block> Build(string text, double fontSize)
    {
        var data = Parse(text);
        var root = new StackPanel { Margin = new Thickness(0, 2, 0, 0) };

        // 1) Weekly limit
        if (data.Meters.Count > 0) root.Children.Add(LimitsCard(data, fontSize));

        // 2) Activity per period
        if (data.Periods.Count > 0) root.Children.Add(PeriodTiles(data.Periods, fontSize));

        // 3) What consumes the most
        if (data.Tips.Count > 0 || data.Periods.Any(x => x.TopSkills is not null || x.TopSubagents is not null))
            root.Children.Add(ContributorsCard(data, fontSize));

        // What wasn't recognised, as is at the end.
        foreach (var u in data.Unknown)
            root.Children.Add(Label(u, fontSize * 0.9, "TextDim", margin: new Thickness(2, 6, 0, 0), wrap: true));

        yield return new BlockUIContainer(root);
    }

    private static Border LimitsCard(Parsed data, double fs)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(Loc.T("Your subscription usage"), fs * 1.08));
        if (data.Subscription)
            stack.Children.Add(Label(Loc.T("Works with your subscription: no per-request charge, there's a weekly limit."), fs * 0.86, "TextDim",
                margin: new Thickness(0, 2, 0, 12), wrap: true));

        bool first = true;
        foreach (var m in data.Meters)
        {
            if (!first) stack.Children.Add(Divider());
            var (label, model) = MeterLabel(m.Label);

            var head = new DockPanel { LastChildFill = true, Margin = new Thickness(0, first ? 0 : 10, 0, 6) };
            var pct = Number($"{m.Percent}{Nbsp}%", first ? fs * 1.7 : fs * 1.05);
            pct.VerticalAlignment = VerticalAlignment.Bottom;
            DockPanel.SetDock(pct, Dock.Right);
            head.Children.Add(pct);
            var names = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
            names.Children.Add(Label(label, first ? fs : fs * 0.92, "Text", bold: first));
            if (model is not null) names.Children.Add(Label(model, fs * 0.82, "TextDim"));
            head.Children.Add(names);
            stack.Children.Add(head);

            // AccentLine: yellow in the dark themes and amber in Light (yellow on paper can't be seen).
            stack.Children.Add(Bar(m.Percent, first ? 10 : 6, first ? "AccentLine" : "TextFaint"));
            if (m.Reset is not null)
                stack.Children.Add(Label(FormatReset(m.Reset), fs * 0.82, "TextDim", margin: new Thickness(0, 6, 0, 0)));
            first = false;
        }
        return Card(stack);
    }

    private static Grid PeriodTiles(List<Period> periods, double fs)
    {
        var grid = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        for (int i = 0; i < periods.Count; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var p = periods[i];
            var s = new StackPanel();
            s.Children.Add(Label(PeriodName(p.Key), fs * 0.84, "TextDim", bold: true));
            var num = new TextBlock { Margin = new Thickness(0, 4, 0, 0) };
            var n = new Run(p.Requests.ToString("N0", Es)) { FontSize = fs * 1.5, FontWeight = FontWeights.ExtraBold };
            Typography.SetNumeralAlignment(n, FontNumeralAlignment.Tabular);
            num.Inlines.Add(n);
            var unit = new Run(Loc.T("  requests")) { FontSize = fs * 0.84 };
            unit.SetResourceReference(TextElement.ForegroundProperty, "TextDim");
            num.Inlines.Add(unit);
            s.Children.Add(num);
            s.Children.Add(Label(p.Sessions == 1 ? Loc.T("1 session") : Loc.F("{0} sessions", p.Sessions), fs * 0.84, "TextDim"));

            var card = Card(s, padding: new Thickness(14, 12, 14, 12));
            card.Margin = new Thickness(i == 0 ? 0 : 5, 0, i == periods.Count - 1 ? 0 : 5, 0);
            Grid.SetColumn(card, i);
            grid.Children.Add(card);
        }
        return grid;
    }

    private static Border ContributorsCard(Parsed data, double fs)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(Loc.T("What uses the most"), fs * 1.05));
        stack.Children.Add(Label(Loc.T("Approximate, only with this PC's sessions. The percentages overlap."),
            fs * 0.82, "TextDim", margin: new Thickness(0, 2, 0, 10), wrap: true));

        var keys = data.Periods.Select(p => p.Key).ToList();
        if (data.Tips.Count > 0)
        {
            var table = new Grid();
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            foreach (var _ in keys) table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });

            // Header: 24 h · 7 days
            table.RowDefinitions.Add(new RowDefinition());
            for (int k = 0; k < keys.Count; k++)
            {
                var h = Label(ShortPeriod(keys[k]), fs * 0.78, "TextDim", bold: true);
                h.HorizontalAlignment = HorizontalAlignment.Right;
                Grid.SetColumn(h, k + 1);
                table.Children.Add(h);
            }

            int row = 1;
            foreach (var (tip, byPeriod) in data.Tips)
            {
                table.RowDefinitions.Add(new RowDefinition());
                var line = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 6, 0, 0) };
                line.SetResourceReference(Border.BorderBrushProperty, "Line");
                Grid.SetRow(line, row);
                Grid.SetColumnSpan(line, keys.Count + 1);
                table.Children.Add(line);

                var t = Label(TranslateTip(tip), fs * 0.92, "Text", wrap: true, margin: new Thickness(0, 12, 12, 0));
                Grid.SetRow(t, row);
                table.Children.Add(t);

                for (int k = 0; k < keys.Count; k++)
                {
                    var v = Label(byPeriod.TryGetValue(keys[k], out var pct) ? $"{pct}{Nbsp}%" : "—", fs * 0.92, "Text", bold: true,
                        margin: new Thickness(0, 12, 0, 0));
                    v.HorizontalAlignment = HorizontalAlignment.Right;
                    Grid.SetRow(v, row);
                    Grid.SetColumn(v, k + 1);
                    table.Children.Add(v);
                }
                row++;
            }
            stack.Children.Add(table);
        }

        // Most used: the longest period (the last) is the most representative.
        if (data.Periods.LastOrDefault(p => p.TopSkills is not null || p.TopSubagents is not null) is { } top)
        {
            stack.Children.Add(Divider(top: 14));
            stack.Children.Add(Label(Loc.F("Most used · {0}", PeriodName(top.Key).ToLower(Es)), fs * 0.82, "TextDim", bold: true,
                margin: new Thickness(0, 10, 0, 6)));
            if (top.TopSkills is not null) stack.Children.Add(KeyValue(Loc.T("Skills"), top.TopSkills, fs));
            if (top.TopSubagents is not null) stack.Children.Add(KeyValue(Loc.T("Subagents"), top.TopSubagents, fs));
        }
        var card = Card(stack);
        card.Margin = new Thickness(0, 10, 0, 0);
        return card;
    }

    // ───────────── Pieces ─────────────

    private static Border Card(UIElement child, Thickness? padding = null)
    {
        var b = new Border { CornerRadius = new CornerRadius(16), Padding = padding ?? new Thickness(16, 14, 16, 14), Child = child };
        b.SetResourceReference(Border.BackgroundProperty, "Panel2");
        return b;
    }

    /// <summary>Card title inside the chat: Nunito ExtraBold (Fredoka is reserved for the brand and window titles).</summary>
    private static TextBlock Heading(string text, double size)
    {
        var t = new TextBlock { Text = text, FontSize = size, FontWeight = FontWeights.ExtraBold, TextWrapping = TextWrapping.Wrap };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        return t;
    }

    /// <summary>Big figure: Nunito ExtraBold. Its digits are already tabular (all 600 units); marked anyway.</summary>
    private static TextBlock Number(string text, double size)
    {
        var t = new TextBlock { Text = text, FontSize = size, FontWeight = FontWeights.ExtraBold, LineHeight = size * 1.05,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
        Typography.SetNumeralAlignment(t, FontNumeralAlignment.Tabular);
        t.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        return t;
    }

    private static TextBlock Label(string text, double size, string brush, bool bold = false, bool wrap = false,
        Thickness? margin = null, string? font = null)
    {
        var t = new TextBlock
        {
            Text = text, FontSize = size,
            FontWeight = bold ? FontWeights.Bold : FontWeights.Normal,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            Margin = margin ?? new Thickness(0),
        };
        t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        if (font is not null) t.SetResourceReference(TextBlock.FontFamilyProperty, font);
        return t;
    }

    private static Grid KeyValue(string key, string value, double fs)
    {
        var g = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(Label(key, fs * 0.9, "TextDim"));
        // «general-purpose 35%» → «35 %» without the «%» wrapping alone onto the next line.
        var v = Label(Regex.Replace(value, @"\s*%", Nbsp + "%"), fs * 0.9, "Text", wrap: true);
        Grid.SetColumn(v, 1);
        g.Children.Add(v);
        return g;
    }

    private static Border Divider(double top = 12)
    {
        var d = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, top, 0, 0) };
        d.SetResourceReference(Border.BorderBrushProperty, "Line");
        return d;
    }

    /// <summary>Bar: rounded track + proportional fill (that doesn't turn into a dot with low values).</summary>
    private static Grid Bar(int pct, double height, string fillBrush)
    {
        pct = Math.Clamp(pct, 0, 100);
        var bar = new Grid { Height = height };
        var track = new Border { CornerRadius = new CornerRadius(height / 2) };
        track.SetResourceReference(Border.BackgroundProperty, "LineStrong"); // "Line" is barely visible on Panel2 in Dark
        bar.Children.Add(track);
        if (pct > 0)
        {
            var fill = new Border { CornerRadius = new CornerRadius(height / 2), HorizontalAlignment = HorizontalAlignment.Left };
            fill.SetResourceReference(Border.BackgroundProperty, fillBrush);
            // Width proportional to the bar's, with a visible minimum of a short «pill».
            bar.SizeChanged += (_, e) => fill.Width = Math.Max(height * 2.2, e.NewSize.Width * pct / 100.0);
            bar.Children.Add(fill);
        }
        return bar;
    }

    private static (string Label, string? Model) MeterLabel(string label) => label switch
    {
        "Current week (all models)" => (Loc.T("Weekly limit"), Loc.T("all models")),
        _ when label.StartsWith("Current week (", StringComparison.Ordinal) => (Loc.T("Weekly limit"), label["Current week (".Length..].TrimEnd(')')),
        "Current session" => (Loc.T("Current session"), null),
        _ => (label, null),
    };

    private static string PeriodName(string key) => key switch
    {
        "24h" => Loc.T("Last 24 hours"),
        "7d" => Loc.T("Last 7 days"),
        "30d" => Loc.T("Last 30 days"),
        _ => Loc.T("Last ") + key,
    };

    private static string ShortPeriod(string key) => key switch { "24h" => "24 h", "7d" => Loc.T("7 days"), "30d" => Loc.T("30 days"), _ => key };

    /// <summary>«Nov 25, 10:59am (Europe/Madrid)» → «Resets on Nov 25 at 10:59».</summary>
    private static string FormatReset(string reset)
    {
        var m = ResetDate().Match(reset);
        if (!m.Success) return Loc.T("Resets: ") + reset;
        var months = new[] { "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec" };
        var es = new[] { "ene", "feb", "mar", "abr", "may", "jun", "jul", "ago", "sep", "oct", "nov", "dic" };
        int mi = Array.IndexOf(months, m.Groups["mon"].Value.ToLowerInvariant());
        int hour = int.Parse(m.Groups["h"].Value);
        if (m.Groups["ampm"].Value.Equals("pm", StringComparison.OrdinalIgnoreCase) && hour < 12) hour += 12;
        if (m.Groups["ampm"].Value.Equals("am", StringComparison.OrdinalIgnoreCase) && hour == 12) hour = 0;
        var min = m.Groups["mm"].Success ? m.Groups["mm"].Value : "00";
        return Loc.F("Resets {1} {0} at {2:00}:{3}", m.Groups["d"].Value, (mi >= 0 ? es[mi] : m.Groups["mon"].Value), hour, min);
    }

    private static string TranslateTip(string tip) => tip switch
    {
        "Start fresh when you switch tasks · run /clear" => Loc.T("Start a new chat when you switch tasks"),
        "Review sessions active over many hours · whole sessions with requests in 8 or more separate hours"
            => Loc.T("Sessions open for many hours straight"),
        _ when tip.StartsWith("Check which model \"", StringComparison.Ordinal)
            => Loc.T("Check which model the subagents use “") + tip.Split('"')[1] + Loc.T("”"),
        _ => tip,
    };

    // «Current week (all models): 2% used · resets Nov 25, 11am (Europe/Madrid)»
    [GeneratedRegex(@"^(?<label>[^:\n]+):\s*(?<pct>\d+)%\s*used(?:\s*·\s*resets\s*(?<reset>.+))?$", RegexOptions.Multiline)]
    private static partial Regex Meter();

    // «Last 24h · 3881 requests · 8 sessions»
    [GeneratedRegex(@"^Last\s+(?<period>\S+)\s*·\s*(?<req>\d+)\s+requests\s*·\s*(?<ses>\d+)\s+sessions")]
    private static partial Regex PeriodLine();

    // «89%  Start fresh when you switch tasks · run /clear»
    [GeneratedRegex(@"^(?<pct>\d+)%\s+(?<text>.+)$")]
    private static partial Regex Contributor();

    // «Top skills: /dataviz 1%»  «Top subagents: general-purpose 55%»
    [GeneratedRegex(@"^Top\s+(?<what>skills|subagents):\s*(?<list>.+)$")]
    private static partial Regex Top();

    // «Nov 25, 10:59am (Europe/Madrid)»
    [GeneratedRegex(@"(?<mon>[A-Za-z]{3})\w*\s+(?<d>\d{1,2}),\s*(?<h>\d{1,2})(?::(?<mm>\d{2}))?\s*(?<ampm>am|pm)", RegexOptions.IgnoreCase)]
    private static partial Regex ResetDate();
}
