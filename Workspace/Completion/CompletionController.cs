using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using Boo.Workspace.Lsp;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;

namespace Boo.Workspace.Completion;

/// <summary>
/// Editor autocompletion. If the language has its server installed, suggestions come from the server
/// (methods, properties, parameters…); if not, or while it starts, the basic one is used:
/// the language's keywords + names from the file and the project.
/// It opens after typing two letters, typing «.» (or another character the server asks for) or with Ctrl+Space.
/// </summary>
public sealed class CompletionController
{
    private readonly TextEditor _editor;
    private readonly LspManager _lsp;
    private readonly ProjectWords _words;
    private CompletionWindow? _window;
    private int _request;
    private int _dismissedWordStart = -1;

    private string? _path;
    private LanguageInfo? _lang;

    public CompletionController(TextEditor editor, LspManager lsp, ProjectWords words)
    {
        _editor = editor;
        _lsp = lsp;
        _words = words;
        editor.TextArea.TextEntering += OnTextEntering;
        editor.TextArea.TextEntered += OnTextEntered;
        editor.PreviewKeyDown += OnPreviewKeyDown;
    }

    /// <summary>The document currently in the editor (null if it's a diff or there's none).</summary>
    public void SetDocument(string? path, LanguageInfo? lang)
    {
        _window?.Close();
        _request++; // whatever was being requested for the previous file is no longer shown
        _path = path;
        _lang = lang;
        _dismissedWordStart = -1;
    }

#if DEBUG
    /// <summary>Tests: like Ctrl+Space at the cursor; returns what shows in the list (with each item's source).</summary>
    internal async Task<List<string>> DevCompleteAsync(int waitMs)
    {
        var (start, prefix) = WordBeforeCaret();
        await OpenCoreAsync(start, prefix, null, explicitRequest: true);
        await Task.Delay(waitMs);
        var list = new List<string> { $"language={_lang?.Name} prefix=«{prefix}» server={(_lang is null ? "-" : (_lsp.GetClientAsync(_lang) is { IsCompletedSuccessfully: true, Result: not null } ? "yes" : "no"))}" };
        if (_window is { } w) list.AddRange(w.CompletionList.CompletionData.Take(15).Select(d => "  " + d.Text + "  · " + d.Description));
        else list.Add("  (no list)");
        _window?.Close();
        return list;
    }
#endif

    /// <summary>The suggestion list is open (Tab and Enter belong to it).</summary>
    public bool IsOpen => _window is not null;

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '$' or '@';

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            var (start, prefix) = WordBeforeCaret();
            _ = OpenAsync(start, prefix, trigger: null, explicitRequest: true);
        }
    }

    private void OnTextEntering(object sender, TextCompositionEventArgs e)
    {
        // A non-word character closes the list without inserting anything (Enter or Tab accept).
        if (_window is not null && e.Text.Length > 0 && !IsWordChar(e.Text[0])) _window.Close();
    }

    private void OnTextEntered(object sender, TextCompositionEventArgs e)
    {
        if (_lang is null || _path is null || e.Text.Length != 1 || _window is not null) return;
        char c = e.Text[0];

        if (IsWordChar(c))
        {
            var (start, prefix) = WordBeforeCaret();
            if (prefix.Length >= 2 && start != _dismissedWordStart && !char.IsDigit(prefix[0]))
                _ = OpenAsync(start, prefix, trigger: null, explicitRequest: false);
        }
        else
        {
            // «.», «->», «::», «<»… when the server says there are suggestions there.
            _ = OpenTriggerAsync(c.ToString());
        }
    }

    private async Task OpenTriggerAsync(string trigger)
    {
        if (_lang is null) return;
        var clientTask = _lsp.GetClientAsync(_lang);
        if (!clientTask.IsCompletedSuccessfully || clientTask.Result is not { } client) return;
        // «.» always (an object's members); the rest, only if the server says there are suggestions there.
        if (trigger != "." && !client.TriggerCharacters.Contains(trigger)) return;
        await OpenAsync(_editor.CaretOffset, "", trigger, explicitRequest: false);
    }

    private (int Start, string Prefix) WordBeforeCaret()
    {
        var doc = _editor.Document;
        int caret = _editor.CaretOffset, start = caret;
        while (start > 0 && IsWordChar(doc.GetCharAt(start - 1))) start--;
        return (start, doc.GetText(start, caret - start));
    }

    private async Task OpenAsync(int start, string prefix, string? trigger, bool explicitRequest)
    {
        // This is fired without awaiting (while typing): any error is logged instead of being silently lost.
        try { await OpenCoreAsync(start, prefix, trigger, explicitRequest); }
        catch (Exception ex) { Services.BooLog.Error($"autocompletado ({_lang?.Name}, «{prefix}»)", ex); }
    }

    private async Task OpenCoreAsync(int start, string prefix, string? trigger, bool explicitRequest)
    {
        if (_lang is not { } lang || _path is not { } path) return;
        int request = ++_request;
        int caretAtRequest = _editor.CaretOffset;

        // 1) Typing a name: the basic list shows RIGHT AWAY (file variables, keywords, names).
        //    No waiting for the language server, which can take seconds while loading the project.
        CompletionWindow? shown = null;
        if (trigger is null)
        {
            var basic = BasicItems(lang, prefix, explicitRequest).ToList();
            if (basic.Count > 0)
            {
                ShowWindow(start, prefix, basic);
                shown = _window;
            }
        }

        // 2) Language server (if installed and already started): its suggestions are added as they arrive.
        //    And the companions (Tailwind in class="…", Angular in templates): their suggestions are added.
        var clientTask = _lsp.GetClientAsync(lang);
        var primary = clientTask.IsCompletedSuccessfully ? clientTask.Result : null;
        var clients = new List<Lsp.LspClient>();
        if (primary is not null) clients.Add(primary);
        clients.AddRange(_lsp.CompanionClients(path));
        if (clients.Count == 0 || !_lsp.IsOpen(path)) return;

        var smart = new List<LspCompletion>();
        try
        {
            await _lsp.FlushAsync(path);
            var line = _editor.Document.GetLineByOffset(caretAtRequest);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var answers = await Task.WhenAll(clients.Select(async c =>
            {
                try { return await c.CompletionAsync(path, line.LineNumber - 1, caretAtRequest - line.Offset, trigger, cts.Token); }
                catch { return (IReadOnlyList<LspCompletion>)[]; }
            }));
            foreach (var a in answers) smart.AddRange(a);
        }
        catch (Exception) { return; } // slow or down: the basic list stays
        if (smart.Count == 0 || request != _request) return;

        // Meanwhile the cursor moved to another word: this response is no longer valid.
        var (nowStart, nowPrefix) = WordBeforeCaret();
        if (trigger is null && nowStart != start) return;
        if (trigger is not null && _editor.CaretOffset < caretAtRequest) return;

        // The server may send over a thousand (everything in scope). First what matches what was typed,
        // and only then trim: otherwise «logger» was left out for coming after the first 400 alphabetically.
        // Order: exact start (case-sensitive) → same start → contains it;
        // and within each group, first what's used in the code (variables, parameters, fields, properties, methods)
        // before .NET types and namespaces.
        // The kinds arrive already in the interface language (LspClient.KindName), so compare with the same texts.
        static int KindRank(string kind) =>
            kind == "variable" || kind == Loc.T("field") || kind == Loc.T("property") || kind == Loc.T("constant") ? 0
            : kind == Loc.T("method") || kind == Loc.T("function") || kind == Loc.T("event") ? 1
            : kind == Loc.T("keyword") ? 3
            : 2;
        var relevant = nowPrefix.Length == 0
            ? smart
            : smart.Where(s => s.Label.Contains(nowPrefix, StringComparison.OrdinalIgnoreCase))
                   .OrderBy(s => s.Label.StartsWith(nowPrefix, StringComparison.Ordinal) ? 0
                               : s.Label.StartsWith(nowPrefix, StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                   .ThenBy(s => KindRank(s.Kind))
                   .ThenBy(s => s.SortKey, StringComparer.Ordinal)
                   .ToList();
        double p = 1000 + relevant.Count;
        var smartItems = relevant.Take(400).Select(s => (ICompletionData)new Item(s.Label, s.InsertText, s.Kind, Describe(s), p--, s.ExtraEdits)).ToList();

        if (shown is not null && _window == shown)
        {
            // The server knows exactly what exists at this point: its list replaces the basic one (which is approximate).
            var data = shown.CompletionList.CompletionData;
            data.Clear();
            foreach (var item in smartItems) data.Add(item);
            shown.CompletionList.SelectItem(nowPrefix);
        }
        else if (_window is null)
        {
            // After «.» (or if there was nothing basic): the server's list.
            ShowWindow(trigger is null ? start : caretAtRequest, nowPrefix, smartItems);
        }
    }

    /// <summary>
    /// Matches if the name contains what was typed (case-insensitive), not only if it starts with it:
    /// «log» finds «_logger», «logger» and «ILogger». The list already puts the ones that start the same first.
    /// </summary>
    private static bool Matches(string word, string prefix, bool explicitRequest) =>
        prefix.Length == 0 ? explicitRequest : word.Contains(prefix, StringComparison.OrdinalIgnoreCase) && word != prefix;

    private IEnumerable<ICompletionData> BasicItems(LanguageInfo lang, string prefix, bool explicitRequest)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { prefix };
        bool Match(string w) => Matches(w, prefix, explicitRequest);
        var text = _editor.Document.Text;

        // Variables that exist where the cursor is (by { } blocks); the rest aren't suggested.
        var symbols = DocumentSymbols.At(text, lang, _editor.CaretOffset);
        foreach (var v in symbols.Visible.Where(Match).Where(seen.Add))
            yield return new Item(v, v, "variable", null, 4);

        // Snippets: «for», «ctor», «rfc»… (also with Tab without opening the list)
        var seenSnippets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in Snippets.For(lang).Where(s => Match(s.Prefix) || s.Prefix == prefix).Where(s => seenSnippets.Add(s.Prefix)))
            yield return new SnippetItem(s, 3.5);

        foreach (var k in lang.Keywords.Where(Match).Where(seen.Add))
            yield return new Item(k, k, Loc.T("keyword"), null, 3);

        // The rest of the names: without out-of-scope variables. In C# and Java, also without lowercase
        // or «_» names (almost always variables, parameters or fields from elsewhere): types, methods, properties… remain.
        bool strictCase = lang.Family is "csharp" or "java";
        bool Usable(string w) => !symbols.Hidden.Contains(w) && (!strictCase || char.IsUpper(w[0]) || w[0] == '@');

        foreach (var w in ProjectWords.FromText(text).Where(Match).Where(Usable).Where(seen.Add).Take(300))
            yield return new Item(w, w, Loc.T("in this file"), null, 2);

        foreach (var w in _words.Get(lang).Where(Match).Where(Usable).Where(seen.Add).Take(300))
            yield return new Item(w, w, Loc.T("in the project"), null, 1);
    }

    private static object? Describe(LspCompletion s)
    {
        var text = string.Join("\n\n", new[] { s.Detail, s.Documentation }.Where(t => !string.IsNullOrWhiteSpace(t)));
        if (text.Length == 0) return null;
        return new TextBlock { Text = text.Length > 1200 ? text[..1200] + Loc.T("…") : text, TextWrapping = TextWrapping.Wrap, MaxWidth = 460 };
    }


    private void ShowWindow(int start, string prefix, List<ICompletionData> items)
    {
        _window?.Close(); // Ctrl+Space with the list already open: a single list, not two
        var window = new CompletionWindow(_editor.TextArea)
        {
            StartOffset = start,
            EndOffset = _editor.CaretOffset,
            CloseWhenCaretAtBeginning = true,
            MinWidth = 280,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            BorderThickness = new Thickness(1),
            SizeToContent = SizeToContent.Height,
            MaxHeight = 320,
        };
        Theme(window);
        foreach (var i in items) window.CompletionList.CompletionData.Add(i);

        window.Closed += (_, _) =>
        {
            if (_window == window) _window = null;
            // If it was closed with Esc without accepting, don't reopen it for the same word.
            if (Keyboard.IsKeyDown(Key.Escape)) _dismissedWordStart = start;
        };
        try
        {
            window.Show();
            _window = window; // only when it's really open: if Show fails, it isn't left «open» forever
            if (prefix.Length > 0) window.CompletionList.SelectItem(prefix);
            if (window.CompletionList.ListBox is { Items.Count: 0 }) window.Close();
        }
        catch
        {
            _window = null;
            throw;
        }
    }

    /// <summary>BooSight's theme colours in the list (AvalonEdit paints it white by default).</summary>
    private static void Theme(CompletionWindow w)
    {
        w.SetResourceReference(Control.BackgroundProperty, "Panel");
        w.SetResourceReference(Control.BorderBrushProperty, "LineStrong");
        w.SetResourceReference(Control.ForegroundProperty, "Text");
        w.SetResourceReference(Control.FontFamilyProperty, "UiFont");
        w.Loaded += (_, _) =>
        {
            var lb = w.CompletionList.ListBox;
            if (lb is null) return;
            lb.Background = Brushes.Transparent;
            lb.BorderThickness = new Thickness(0);
            lb.SetResourceReference(Control.ForegroundProperty, "Text");
            lb.ItemContainerStyle = ItemStyle.Value;
        };
    }

    private static readonly Lazy<Style> ItemStyle = new(() => (Style)XamlReader.Parse(
        """
        <Style TargetType="ListBoxItem" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
               xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="ListBoxItem">
                <Border x:Name="b" Background="Transparent" CornerRadius="9" Padding="10,4" Margin="4,1">
                  <ContentPresenter/>
                </Border>
                <ControlTemplate.Triggers>
                  <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="b" Property="Background" Value="{DynamicResource HoverWash}"/></Trigger>
                  <Trigger Property="IsSelected" Value="True"><Setter TargetName="b" Property="Background" Value="{DynamicResource Panel2}"/></Trigger>
                </ControlTemplate.Triggers>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
        </Style>
        """));

    /// <summary>A snippet in the list: choosing it writes the code with its placeholders (Tab jumps to the next).</summary>
    private sealed class SnippetItem(CodeSnippet snippet, double priority) : ICompletionData
    {
        public ImageSource? Image => null;
        public string Text => snippet.Prefix;
        public object Description => System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Replace(snippet.Body, @"\$\{\d+:([^}]*)\}", "$1"), @"\$\{\d+\}|\$\d+", "").Replace("\t", "    ");
        public double Priority => priority;
        public object Content
        {
            get
            {
                var panel = new DockPanel { LastChildFill = true };
                var k = new TextBlock { Text = Loc.F("snippet · {0}", snippet.Title), FontSize = 11.5, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                k.SetResourceReference(TextBlock.ForegroundProperty, "AccentText");
                DockPanel.SetDock(k, Dock.Right);
                var t = new TextBlock { Text = snippet.Prefix, VerticalAlignment = VerticalAlignment.Center };
                t.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
                panel.Children.Add(k);
                panel.Children.Add(t);
                return panel;
            }
        }

        public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs)
        {
            textArea.Caret.Offset = completionSegment.EndOffset;
            Snippets.Insert(textArea, snippet, completionSegment.Offset);
        }
    }

    /// <summary>A suggestion in the list: the name in mono and, on the right, what kind it is.</summary>
    private sealed class Item(string label, string insert, string kind, object? description, double priority,
                              IReadOnlyList<Lsp.LspTextEdit>? extra = null) : ICompletionData
    {
        private object? _content;

        public ImageSource? Image => null;
        public string Text => label;
        public object Description => description!;
        public double Priority => priority;

        public object Content => _content ??= Build();

        private object Build()
        {
            var panel = new DockPanel { LastChildFill = true };
            var k = new TextBlock { Text = kind, FontSize = 11.5, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            k.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint"); // like the type in the chat's commands menu
            DockPanel.SetDock(k, Dock.Right);
            var t = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            t.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
            panel.Children.Add(k);
            panel.Children.Add(t);
            return panel;
        }

        /// <summary>
        /// Writes the suggestion and, if the server asks, whatever goes with it (the «using»/«import» at the top).
        /// All in one step: Ctrl+Z undoes it together.
        /// </summary>
        public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs)
        {
            var doc = textArea.Document;
            // «@bind-» already typed and «@bind-Value» is chosen: what was typed before the word («@bind-») is replaced too,
            // instead of ending up as «@bind-@bind-Value». Works for any name with «-», «:» or «.» (v-model, bind:value…).
            int back = 0;
            for (int k = 1; k <= Math.Min(40, completionSegment.Offset); k++)
            {
                var typed = doc.GetText(completionSegment.Offset - k, k + completionSegment.Length);
                if (char.IsWhiteSpace(typed[0]) || typed[0] is '<' or '"' or '\'' or '(' or '{') break;
                if (insert.StartsWith(typed, StringComparison.OrdinalIgnoreCase)) back = k;
            }
            if (back > 0) completionSegment = new ICSharpCode.AvalonEdit.Document.TextSegment { StartOffset = completionSegment.Offset - back, EndOffset = completionSegment.EndOffset };
            if (extra is not { Count: > 0 }) { doc.Replace(completionSegment, insert); return; }
            var resolved = extra.Select(e => (Pos: EditorAssist.Offsets(doc, e.Range), e.NewText)).ToList();
            string Nl(string t) => doc.Text.Contains("\r\n") && !t.Contains("\r\n") ? t.Replace("\n", "\r\n") : t;
            int segStart = completionSegment.Offset, segEnd = completionSegment.EndOffset;
            doc.BeginUpdate();
            try
            {
                foreach (var (pos, text) in resolved.Where(r => r.Pos.Start >= segEnd).OrderByDescending(r => r.Pos.Start))
                    doc.Replace(pos.Start, pos.End - pos.Start, Nl(text));
                doc.Replace(segStart, segEnd - segStart, insert);
                foreach (var (pos, text) in resolved.Where(r => r.Pos.End <= segStart).OrderByDescending(r => r.Pos.Start))
                    doc.Replace(pos.Start, pos.End - pos.Start, Nl(text));
            }
            finally { doc.EndUpdate(); }
        }
    }
}
