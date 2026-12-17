using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Boo.Workspace.Completion;
using Boo.Workspace.Lsp;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;

namespace Boo.Workspace;

/// <summary>
/// Understanding the code, like in VS Code: underlined errors and the Problems list (Ctrl+Shift+M), go to definition
/// (F12 or Ctrl+click), all references (Shift+F12), hover information, renaming a symbol
/// across the project (F2), formatting (Shift+Alt+F), commenting lines (Ctrl+/) and folding blocks.
/// What the language server knows (if installed); without it, go to definition searches for the declaration in the
/// project, and formatting only works for JSON.
/// </summary>
public partial class WorkspaceWindow
{
    private readonly Dictionary<TextEditor, EditorAssist> _assists = [];
    private EditorAssist? _mainAssist;
    private ToolTip? _hoverTip;
    private Button? _problemsButton;
    private TextBlock? _problemsText;
    private Popup? _listPopup;

    private void InitCodeIntel()
    {
        _mainAssist = Attach(Editor, () => _vm.ActiveDocument is { IsDiff: false } d ? d.FullPath : null);
        _mainAssist.Busy = () => _completion?.IsOpen ?? false;

        int queued = 0;
        _vm.Lsp.DiagnosticsChanged += path =>
        {
            if (Interlocked.Exchange(ref queued, 1) != 0) return;
            Dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref queued, 0);
                foreach (var a in _assists.Values) a.RefreshDiagnostics();
                UpdateProblemsButton();
                RefreshProblemsTab();
            }, DispatcherPriority.Background);
        };

        // Project with Tailwind or Angular without its server: offer to install it (once, without insisting).
        Loaded += async (_, _) =>
        {
            if (_vm.IsGeneralChat) return;
            var root = _vm.Root;
            var missing = await Task.Run(() => LanguageServers.All.Where(s => s.Companion && (s.AppliesTo?.Invoke(root) ?? false) && LanguageServers.Locate(s) is null).ToList());
            foreach (var s in missing)
                Services.Troubles.Report(new Services.Trouble("lsp-" + s.Name,
                    Loc.F("This project uses {0}: install its language server to get its suggestions and warnings in the editor.", s.Name), Loc.T("Install"), async _ =>
                    {
                        await Ai.AgentInstaller.RunInTerminalAsync(Loc.F("Install {0}", s.Name), LanguageServers.InstallScript(s));
                        Lsp.LanguageServers.ForgetMissing(); // already installed: look again now
                        return Loc.T("Done: close and reopen the files so it's used.");
                    }) { IsInfo = true });
        };

        // Ctrl+click: go to definition
        Editor.TextArea.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            var pos = Editor.GetPositionFromPoint(e.GetPosition(Editor));
            if (pos is null) return;
            Editor.TextArea.Caret.Position = pos.Value;
            e.Handled = true;
            _ = GoToDefinitionAsync();
        };

        // What's in the bottom bar: «2 errors · 1 warning» (click: the list)
        if (EditorStatusItems is { } right)
        {
            _problemsText = new TextBlock { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
            _problemsButton = new Button
            {
                Content = _problemsText, Style = (Style)FindResource("GhostButton"), MinHeight = 0, Padding = new Thickness(10, 2, 10, 2),
                Margin = new Thickness(0, 0, 12, 0), Visibility = Visibility.Collapsed, Cursor = Cursors.Hand,
                ToolTip = Loc.T("Code errors and warnings (Ctrl+Shift+M)"),
            };
            _problemsButton.Click += (_, _) => ShowProblems();
            right.Children.Insert(0, _problemsButton);
            UpdateProblemsButton();
        }
    }

    /// <summary>Folding, pairs, auto-close, commenting and squiggles in an editor (the main one or a side one).</summary>
    private EditorAssist Attach(TextEditor editor, Func<string?> path)
    {
        var assist = new EditorAssist(editor, path, p => _vm.Lsp.DiagnosticsFor(p));
        _assists[editor] = assist;
        AttachDebug(editor, path); // breakpoint margin
        var tv = editor.TextArea.TextView;
        tv.MouseHover += async (_, e) => await HoverAsync(editor, assist, path, e);
        tv.MouseHoverStopped += (_, _) => { if (_hoverTip is not null) _hoverTip.IsOpen = false; ScheduleTypeCardClose(editor); };
        editor.TextArea.PreviewKeyDown += (_, _) => CloseTypeCard();
        tv.ScrollOffsetChanged += (_, _) => CloseTypeCard();
        return assist;
    }

    /// <summary>The editor you're in (the side one if it has focus) and its file.</summary>
    private (TextEditor Editor, EditorAssist? Assist, string? Path) CodeTarget()
    {
        if (Panes.FirstOrDefault(p => p.IsKeyboardFocusWithin) is { Document: { IsDiff: false } d } pane)
            return (pane.Editor, _assists.GetValueOrDefault(pane.Editor), d.FullPath);
        return (Editor, _mainAssist, _vm.ActiveDocument is { IsDiff: false } a ? a.FullPath : null);
    }

    private static (int Line, int Char) LspPos(TextEditor ed, int offset)
    {
        var line = ed.Document.GetLineByOffset(offset);
        return (line.LineNumber - 1, offset - line.Offset);
    }

    private static (int Start, string Word) WordAt(TextDocument doc, int offset)
    {
        int s = offset, e = offset;
        while (s > 0 && (char.IsLetterOrDigit(doc.GetCharAt(s - 1)) || doc.GetCharAt(s - 1) == '_')) s--;
        while (e < doc.TextLength && (char.IsLetterOrDigit(doc.GetCharAt(e)) || doc.GetCharAt(e) == '_')) e++;
        return (s, doc.GetText(s, e - s));
    }

    // ───────────── Short notices next to the cursor ─────────────

    private void Hint(TextEditor ed, string text)
    {
        var tip = new ToolTip
        {
            Content = text, PlacementTarget = ed.TextArea, Placement = PlacementMode.Relative,
            HorizontalOffset = ed.TextArea.Caret.CalculateCaretRectangle().Left - ed.TextArea.TextView.ScrollOffset.X + 40,
            VerticalOffset = ed.TextArea.Caret.CalculateCaretRectangle().Bottom - ed.TextArea.TextView.ScrollOffset.Y + 6,
        };
        tip.IsOpen = true;
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.8) };
        t.Tick += (_, _) => { t.Stop(); tip.IsOpen = false; };
        t.Start();
    }

    private string NoServerText(string? path)
    {
        var lang = path is null ? null : Languages.Detect(path);
        return lang is not null && LanguageServers.For(lang.Id) is { } s
            ? Loc.F("This needs smart completion for {0} ({1}): use the “Install” notice above.", lang.Name, s.Name)
            : Loc.T("This file type has no language server.");
    }

    // ───────────── Hover information ─────────────

    private async Task HoverAsync(TextEditor ed, EditorAssist assist, Func<string?> pathOf, MouseEventArgs e)
    {
        if (ed.Document is not { } doc || pathOf() is not { } path) return;
        var pos = ed.TextArea.TextView.GetPositionFloor(e.GetPosition(ed.TextArea.TextView) + ed.TextArea.TextView.ScrollOffset);
        if (pos is null) return;
        int offset = doc.GetOffset(pos.Value.Location);
        var parts = new List<string>();
        string? problem = assist.DiagnosticAt(offset) is { } dg
            ? (dg.Severity <= 1 ? "✗ " : dg.Severity == 2 ? "⚠ " : "ⓘ ") + dg.Message + (dg.Source is null ? "" : $"  ({dg.Source}{(dg.Code is null ? "" : " " + dg.Code)})")
            : null;
        // A project model (or something of that type): the card with its properties, which can be browsed and clicked.
        if (await TypeCardAtAsync(doc, offset, path) is { } card)
        {
            if (!ed.TextArea.TextView.IsMouseOver) return;
            if (_hoverTip is not null) _hoverTip.IsOpen = false;
            ShowTypeCard(ed, card.Info, card.Label, problem);
            return;
        }
        if (assist.DiagnosticAt(offset) is { } d)
            parts.Add(problem!);
        else if (WordAt(doc, offset).Word.Length > 0 && await _vm.Lsp.ClientForAsync(path) is { } client)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var (line, ch) = LspPos(ed, offset);
                if (await client.HoverAsync(path, line, ch, cts.Token) is { } text) parts.Add(CleanMarkdown(text));
            }
            catch { /* lento o sin respuesta: no se enseña nada */ }
        }
        if (parts.Count == 0 || !ed.TextArea.TextView.IsMouseOver) return;
        _hoverTip ??= new ToolTip { MaxWidth = 620 };
        var tb = new TextBlock { Text = string.Join("\n\n", parts), TextWrapping = TextWrapping.Wrap, MaxWidth = 600 };
        tb.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
        tb.FontSize = 12.5;
        _hoverTip.Content = tb;
        _hoverTip.PlacementTarget = ed.TextArea.TextView;
        _hoverTip.Placement = PlacementMode.MousePoint;
        _hoverTip.IsOpen = true;
    }

    /// <summary>The server's Markdown, as text: no ```, ** or links.</summary>
    private static string CleanMarkdown(string md)
    {
        var s = Regex.Replace(md, @"```\w*\r?\n?", "");
        s = Regex.Replace(s, @"\*\*(.+?)\*\*", "$1");
        s = Regex.Replace(s, @"\[([^\]]+)\]\([^)]+\)", "$1");
        s = Regex.Replace(s, @"(?m)^\s*---\s*$", "");
        s = Regex.Replace(s, @"\n{3,}", "\n\n");
        var t = s.Trim();
        return t.Length > 2500 ? t[..2500] + "…" : t;
    }

    // ───────────── Go to definition ─────────────

    private async Task GoToDefinitionAsync()
    {
        var (ed, _, path) = CodeTarget();
        if (path is null || ed.Document is null) return;
        int offset = ed.CaretOffset;
        var (_, word) = WordAt(ed.Document, offset);
        if (await _vm.Lsp.ClientForAsync(path) is { } client)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var (line, ch) = LspPos(ed, offset);
                // Only what's on disk (a library type arrives as «metadata» and can't be opened).
                var found = (await client.DefinitionAsync(path, line, ch, cts.Token)).Where(l => File.Exists(l.Path)).ToList();
                if (found.Count == 1) { Navigate(found[0].Path, found[0].Range); return; }
                if (found.Count > 1) { ShowLocations(Loc.F("Definitions of “{0}”", word), found); return; }
            }
            catch { /* sin respuesta: se busca a mano */ }
        }
        if (word.Length == 0) return;
        // A project type (class, record…): straight to it, searching all the workspace's folders.
        if (char.IsUpper(word[0]) && await GoToTypeAsync(ed, path, offset, viaVariable: false)) return;
        // No server (or it doesn't find it): the most likely declaration in the project.
        int fromLine = ed.Document.GetLineByOffset(offset).LineNumber - 1;
        var guess = await Task.Run(() => FindDeclaration(path, word, fromLine));
        if (guess.Count == 1) Navigate(guess[0].Path, guess[0].Range);
        else if (guess.Count > 1) ShowLocations(Loc.F("Which of these is “{0}”?", word), guess);
        // You're already on «SelectedShipment»'s declaration: F12 goes to its type.
        else if (!await GoToTypeAsync(ed, path, offset, viaVariable: true)) Hint(ed, Loc.F("Couldn't find where “{0}” is defined.", word));
    }

    /// <summary>
    /// Searches for «class X», «def X», «function X», «fn X», «X = …» and similar in the project's files of the same
    /// language (the open file first). It's an approximation: the exact answer comes from the language server.
    /// </summary>
    private List<LspLocation> FindDeclaration(string path, string word, int fromLine = -1)
    {
        var lang = Languages.Detect(path);
        var exts = lang is null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetExtension(path) }
            : Languages.All.Where(l => l.Family == lang.Family).SelectMany(l => l.Extensions).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var w = Regex.Escape(word);
        var decl = new Regex(
            $@"\b(class|interface|struct|record|enum|trait|type|module|namespace|object|def|fun|func|function|fn|sub|macro|protocol|extension|typealias|let|const|var|val)\s+{w}\b" +
            $@"|\b{w}\s*(=\s*(\(|async\b|function\b)|\(\)\s*=>)" +
            $@"|^\s*(public|private|protected|internal|static|async|override|virtual|export|abstract|readonly|sealed|partial|\s)*" +
            $@"(?!(new|return|await|throw|else|case|yield|in|is|as|typeof|nameof|sizeof|default|var|let|const|using|goto)\b)[\w<>\[\],.?]+\s+{w}\s*(\(|\{{|=|;)",
            RegexOptions.Multiline);
        // «class X», «def X», «fn X»… count more than «X(» or «Type X =»: if there are any of those, only those.
        var typeDecl = new Regex($@"\b(class|interface|struct|record|enum|trait|type|module|namespace|object|def|fun|func|function|fn|sub|macro|protocol|extension|typealias)\s+{w}\b");
        var strong = new List<LspLocation>();
        var weak = new List<LspLocation>();
        List<LspLocation> Best() => strong.Count > 0 ? strong : weak;
        IEnumerable<string> files = [path, .. _vm.AllRoots.SelectMany(ProjectFiles.Enumerate).Distinct(StringComparer.OrdinalIgnoreCase).Where(f => exts.Contains(Path.GetExtension(f)) && !f.Equals(path, StringComparison.OrdinalIgnoreCase)).Take(4000)];
        foreach (var f in files)
        {
            string text;
            try { if (new FileInfo(f).Length > 1_500_000) continue; text = File.ReadAllText(f); } catch { continue; }
            foreach (Match m in decl.Matches(text))
            {
                int at = text.IndexOf(word, m.Index, StringComparison.Ordinal);
                if (at < 0) continue;
                int line = text.AsSpan(0, at).Count('\n');
                if (f == path && line == fromLine) continue; // where you already are isn't the definition
                int col = at - (text.LastIndexOf('\n', Math.Max(0, at - 1)) + 1);
                (typeDecl.IsMatch(m.Value) ? strong : weak).Add(new LspLocation(f, new LspRange(line, col, line, col + word.Length)));
                if (strong.Count + weak.Count >= 40) return Best();
            }
            if (f == path && strong.Count + weak.Count > 0) return Best(); // in the file itself: that one
        }
        return Best();
    }

    private void Navigate(string path, LspRange r)
    {
        OpenSearchHit(new SearchHitRow
        {
            Path = path, Line = r.StartLine + 1, Column = r.StartChar,
            Length = r.EndLine == r.StartLine ? Math.Max(0, r.EndChar - r.StartChar) : 0, Before = "", Match = "", After = "",
        });
    }

    // ───────────── References ─────────────

    private async Task FindReferencesAsync()
    {
        var (ed, _, path) = CodeTarget();
        if (path is null || ed.Document is null) return;
        var (_, word) = WordAt(ed.Document, ed.CaretOffset);
        if (await _vm.Lsp.ClientForAsync(path) is not { } client)
        {
            // No server: text search in the project (whole word).
            if (word.Length > 0) Hint(ed, NoServerText(path));
            return;
        }
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var (line, ch) = LspPos(ed, ed.CaretOffset);
            var found = await client.ReferencesAsync(path, line, ch, cts.Token);
            if (found.Count == 0) Hint(ed, Loc.F("No references to “{0}”.", word));
            else ShowLocations(Loc.F("{0} references to “{1}”", found.Count, word), found);
        }
        catch { Hint(ed, Loc.T("The language server didn't answer.")); }
    }

    // ───────────── Floating list (references, several definitions, problems) ─────────────

    private sealed record LocationRow(string Path, LspRange Range, string Icon, string Title, string Detail, Brush? IconBrush);

    private void ShowLocations(string title, IEnumerable<LspLocation> locations) =>
        ShowList(title, locations.Select(l => new LocationRow(l.Path, l.Range, "", LinePreview(l), $"{Rel(l.Path)}:{l.Range.StartLine + 1}", null)).ToList());

    private string Rel(string path)
    {
        var root = _vm.RootOf(path) ?? _vm.Root;
        try { return Path.GetRelativePath(root, path); } catch { return path; }
    }

    private string LinePreview(LspLocation l)
    {
        var open = _vm.Documents.FirstOrDefault(d => !d.IsDiff && string.Equals(d.FullPath, l.Path, StringComparison.OrdinalIgnoreCase))?.Document;
        try
        {
            string? line = open is not null && l.Range.StartLine < open.LineCount
                ? open.GetText(open.GetLineByNumber(l.Range.StartLine + 1))
                : File.ReadLines(l.Path).Skip(l.Range.StartLine).FirstOrDefault();
            line = line?.Trim() ?? "";
            return line.Length > 140 ? line[..140] + "…" : line;
        }
        catch { return ""; }
    }

    private static readonly Lazy<Style> ListItemStyle = new(() => (Style)System.Windows.Markup.XamlReader.Parse(
        """
        <Style TargetType="ListBoxItem" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
               xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="ListBoxItem">
                <Border x:Name="b" Background="Transparent" CornerRadius="9" Padding="8,4" Margin="2,1">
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

    private void ShowList(string title, List<LocationRow> rows)
    {
        _listPopup ??= new Popup { StaysOpen = false, AllowsTransparency = true, Placement = PlacementMode.Center, PopupAnimation = PopupAnimation.Fade };
        var list = new ListBox { MaxHeight = 420, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Focusable = true };
        list.ItemContainerStyle = ListItemStyle.Value;
        list.SetResourceReference(Control.ForegroundProperty, "Text");
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        foreach (var r in rows)
        {
            var icon = new TextBlock { Text = r.Icon, Width = r.Icon.Length > 0 ? 20 : 0, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Top };
            if (r.IconBrush is not null) icon.Foreground = r.IconBrush;
            var main = new TextBlock { Text = r.Title, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13 };
            main.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
            var sub = new TextBlock { Text = r.Detail, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0) };
            sub.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
            var stack = new StackPanel { Children = { main, sub } };
            var row = new DockPanel { Margin = new Thickness(4, 3, 4, 3), Children = { icon, stack } };
            DockPanel.SetDock(icon, Dock.Left);
            var li = new ListBoxItem { Content = row, Tag = r, Padding = new Thickness(8, 4, 8, 4) };
            System.Windows.Automation.AutomationProperties.SetName(li, $"{main.Text}, {sub.Text}");
            list.Items.Add(li);
        }
        void Go()
        {
            if (list.SelectedItem is ListBoxItem { Tag: LocationRow r })
            {
                _listPopup!.IsOpen = false;
                Navigate(r.Path, r.Range);
            }
        }
        list.MouseLeftButtonUp += (_, _) => Go();
        var backTo = CodeTarget().Editor;
        list.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Go(); e.Handled = true; } else if (e.Key == Key.Escape) { _listPopup!.IsOpen = false; backTo.Focus(); e.Handled = true; } };

        var header = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 13.5, Margin = new Thickness(12, 2, 12, 8) };
        header.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var border = new Border
        {
            CornerRadius = new CornerRadius(14), Padding = new Thickness(6, 10, 6, 8), Width = 640, BorderThickness = new Thickness(1),
            Child = new DockPanel { Children = { header, list } },
        };
        DockPanel.SetDock(header, Dock.Top);
        border.SetResourceReference(Border.BackgroundProperty, "Panel");
        border.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
        border.Effect = TryFindResource("FloatShadow") as System.Windows.Media.Effects.Effect;
        _listPopup.Child = new Border { Padding = new Thickness(16), Child = border };
        _listPopup.PlacementTarget = EditorSplitHost;
        _listPopup.IsOpen = true;
        if (list.Items.Count > 0)
        {
            list.SelectedIndex = 0;
            Dispatcher.BeginInvoke(() => (list.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus(), DispatcherPriority.Input);
        }
    }

    // ───────────── Problems ─────────────

    private void UpdateProblemsButton()
    {
        if (_problemsButton is null || _problemsText is null) return;
        var all = _vm.Lsp.AllDiagnostics.Values.SelectMany(l => l).ToList();
        int errors = all.Count(d => d.Severity <= 1), warnings = all.Count(d => d.Severity == 2);
        _problemsButton.Visibility = Visibility.Visible;
        _problemsText.Inlines.Clear();
        if (errors + warnings == 0) _problemsText.Inlines.Add(new System.Windows.Documents.Run(Loc.T("Errors")));
        if (errors > 0)
        {
            var r = new System.Windows.Documents.Run(Loc.F("✗ {0}", errors)) { FontWeight = FontWeights.SemiBold };
            r.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Err");
            _problemsText.Inlines.Add(r);
        }
        if (warnings > 0)
        {
            if (errors > 0) _problemsText.Inlines.Add(new System.Windows.Documents.Run("   "));
            var r = new System.Windows.Documents.Run(Loc.F("⚠ {0}", warnings)) { FontWeight = FontWeights.SemiBold };
            r.Foreground = new SolidColorBrush(TryFindResource("SynMeta") is Color c ? c : Color.FromRgb(0xE5, 0xA2, 0x4A));
            _problemsText.Inlines.Add(r);
        }
        System.Windows.Automation.AutomationProperties.SetName(_problemsButton, errors + warnings == 0 ? Loc.T("Errors: none")
            : Loc.F("{0} errors, {1} warnings", errors, warnings));
    }

    private void ShowProblems() => ShowProblemsTab();

    // ───────────── Rename ─────────────

    private void StartRenameSymbol()
    {
        var (ed, _, path) = CodeTarget();
        if (path is null || ed.Document is null || ed.IsReadOnly) return;
        var (start, word) = WordAt(ed.Document, ed.CaretOffset);
        if (word.Length == 0) return;
        var box = new TextBox { Text = word, MinWidth = 220, Padding = new Thickness(8, 4, 8, 4), FontSize = 13.5 };
        box.SetResourceReference(Control.FontFamilyProperty, "Mono");
        var label = new TextBlock { Text = Loc.T("Rename across the project · Enter to apply, Esc to cancel"), FontSize = 11.5, Margin = new Thickness(2, 6, 0, 0) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        var border = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(8), BorderThickness = new Thickness(1), Child = new StackPanel { Children = { box, label } } };
        border.SetResourceReference(Border.BackgroundProperty, "Panel");
        border.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
        var caretRect = ed.TextArea.Caret.CalculateCaretRectangle();
        var popup = new Popup
        {
            Child = border, StaysOpen = false, AllowsTransparency = true, PlacementTarget = ed.TextArea.TextView, Placement = PlacementMode.Relative,
            HorizontalOffset = caretRect.Left - ed.TextArea.TextView.ScrollOffset.X - 10, VerticalOffset = caretRect.Bottom - ed.TextArea.TextView.ScrollOffset.Y + 4,
        };
        popup.Closed += (_, _) => { if (!ed.IsKeyboardFocusWithin) ed.Focus(); }; // however it closes, the keyboard goes back to the code
        box.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Escape) { popup.IsOpen = false; ed.Focus(); e.Handled = true; }
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            popup.IsOpen = false;
            var newName = box.Text.Trim();
            if (newName.Length == 0 || newName == word) return;
            await RenameSymbolAsync(ed, path, start, word, newName);
        };
        popup.IsOpen = true;
        Dispatcher.BeginInvoke(() => { box.Focus(); box.SelectAll(); }, DispatcherPriority.Input);
    }

    private async Task RenameSymbolAsync(TextEditor ed, string path, int offset, string oldName, string newName)
    {
        if (await _vm.Lsp.ClientForAsync(path) is not { } client) { Hint(ed, NoServerText(path)); return; }
        Dictionary<string, List<LspTextEdit>>? changes;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var (line, ch) = LspPos(ed, offset);
            changes = await client.RenameAsync(path, line, ch, newName, cts.Token);
        }
        catch { changes = null; }
        if (changes is null || changes.Count == 0) { Hint(ed, Loc.F("“{0}” can't be renamed here.", oldName)); return; }
        int files = 0, edits = 0;
        foreach (var (file, list) in changes)
        {
            if (list.Count == 0) continue;
            if (ApplyEdits(file, list)) { files++; edits += list.Count; }
        }
        ed.Focus();
        Hint(ed, Loc.F("“{0}” → “{1}”: {2} changes in {3} files. Open files are left unsaved (Ctrl+Shift+S saves all).", oldName, newName, edits, files));
    }

    /// <summary>Applies changes to a file: in the editor if open (it can be undone), otherwise on disk.</summary>
    private bool ApplyEdits(string file, IReadOnlyList<LspTextEdit> edits)
    {
        var open = _vm.Documents.FirstOrDefault(d => !d.IsDiff && string.Equals(d.FullPath, file, StringComparison.OrdinalIgnoreCase))?.Document;
        if (open is not null) { ApplyEdits(open, edits); return true; }
        try
        {
            // With whatever encoding it has (UTF-8 with or without BOM, UTF-16, Windows-1252): forcing a UTF-8 read
            // permanently mangled old files' accents.
            var text = Checkpoint.Decode(File.ReadAllBytes(file), out var enc);
            var doc = new TextDocument(text);
            ApplyEdits(doc, edits);
            File.WriteAllBytes(file, [.. enc.GetPreamble(), .. enc.GetBytes(doc.Text)]);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Services.BooLog.Error("aplicar cambios en " + file, ex);
            return false;
        }
    }

    private static void ApplyEdits(TextDocument doc, IReadOnlyList<LspTextEdit> edits)
    {
        var resolved = edits.Select(e => (Pos: EditorAssist.Offsets(doc, e.Range), e.NewText))
            .OrderByDescending(e => e.Pos.Start).ThenByDescending(e => e.Pos.End).ToList();
        bool crlf = doc.Text.Contains("\r\n"); // once (doc.Text copies the whole document)
        doc.BeginUpdate();
        try
        {
            foreach (var (pos, text) in resolved)
                doc.Replace(pos.Start, pos.End - pos.Start, text.Contains("\r\n") || !crlf ? text : text.Replace("\n", "\r\n"));
        }
        finally { doc.EndUpdate(); }
    }

    // ───────────── Format ─────────────

    /// <summary>
    /// Formatting: the language's tool if installed (Prettier, ruff/black, gofmt, rustfmt…), otherwise the
    /// language server, and for C#/VB without a server, dotnet format. <paramref name="quiet"/>: when saving, no notices
    /// if there's nothing to format with.
    /// </summary>
    private async Task FormatDocumentAsync(bool quiet = false)
    {
        var (ed, _, path) = CodeTarget();
        if (path is null || ed.Document is null || ed.IsReadOnly) return;
        var doc = ed.Document;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        int caretLine = ed.TextArea.Caret.Line, caretCol = ed.TextArea.Caret.Column;
        var version = doc.Version;
        // If you typed while formatting, the new text isn't overwritten with the result (which is from the earlier text).
        bool Changed() => doc.Version.CompareAge(version) != 0;

        void Replace(string formatted)
        {
            if (Changed()) { if (!quiet) Hint(ed, Loc.T("You typed while formatting: nothing was changed.")); return; }
            var nl = doc.Text.Contains("\r\n") ? "\r\n" : "\n";
            formatted = formatted.Replace("\r\n", "\n").Replace("\n", nl);
            if (formatted == doc.Text) { if (!quiet) Hint(ed, Loc.T("Already well formatted.")); return; }
            doc.Replace(0, doc.TextLength, formatted);
            ed.TextArea.Caret.Line = Math.Min(caretLine, doc.LineCount);
            ed.TextArea.Caret.Column = caretCol;
        }

        // 1) The language's tool (not C#: there the server wins; dotnet format is the last resort because it saves).
        Formatters.Result? tool = null;
        if (ext is not (".cs" or ".vb") && Formatters.Knows(path))
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            tool = await Formatters.FormatAsync(path, doc.Text, _vm.RootOf(path) ?? _vm.Root, cts.Token);
            if (tool.Text is not null) { Replace(tool.Text); return; }
        }

        // 2) The language server
        if (await _vm.Lsp.ClientForAsync(path) is { } client && client.Can("documentFormattingProvider"))
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var edits = await client.FormattingAsync(path, ed.Options.IndentationSize, ed.Options.ConvertTabsToSpaces, cts.Token);
                if (edits.Count == 0) { if (!quiet) Hint(ed, Loc.T("Already well formatted.")); return; }
                if (Changed()) { if (!quiet) Hint(ed, Loc.T("You typed while formatting: nothing was changed.")); return; }
                ApplyEdits(doc, edits);
                ed.TextArea.Caret.Line = Math.Min(caretLine, doc.LineCount);
                ed.TextArea.Caret.Column = caretCol;
                return;
            }
            catch { if (!quiet) Hint(ed, Loc.T("The language server didn't answer.")); return; }
        }

        // 3) C# and VB without a server: dotnet format (on the saved file)
        if (ext is ".cs" or ".vb")
        {
            if (!quiet) Hint(ed, Loc.T("Formatting with dotnet format…"));
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            tool = await Formatters.FormatAsync(path, doc.Text, _vm.RootOf(path) ?? _vm.Root, cts.Token);
            if (tool.Text is not null) { Replace(tool.Text); return; }
        }

        // 4) JSON with nothing installed: reindented here
        if (ext == ".json")
        {
            try
            {
                var node = JsonNode.Parse(doc.Text);
                var pretty = node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
                if (pretty is not null) Replace(pretty + "\n");
            }
            catch (JsonException) { if (!quiet) Hint(ed, Loc.T("The JSON has an error or comments: can't format it.")); }
            return;
        }

        if (quiet) return;
        if (tool?.Error is { } error) Hint(ed, Loc.F("{0}: {1}", tool.Tool ?? "", error));
        else if (tool?.Missing is { } missing) Hint(ed, Loc.F("To format this file install {0}.", missing));
        else Hint(ed, NoServerText(path));
    }

    /// <summary>Ctrl+S with «Format on save»: format first, then save.</summary>
    private async Task FormatThenSaveAsync()
    {
        var (ed, _, path) = CodeTarget();
        var doc = Panes.FirstOrDefault(p => p.Editor == ed)?.Document ?? _vm.ActiveDocument;
        try { await FormatDocumentAsync(quiet: true); }
        catch (Exception ex) { Services.BooLog.Error("format on save", ex); }
        if (doc is { IsDiff: false }) _vm.TrySave(doc);
    }

    private bool FormatOnSaveApplies(KeyEventArgs e) =>
        e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && _vm.Settings.Current.FormatOnSave
        && (Editor.IsKeyboardFocusWithin || Panes.Any(p => p.Editor.IsKeyboardFocusWithin)) && CodeTarget().Path is not null;

    // ───────────── Commands ─────────────

    private bool InCodeEditor() => (Editor.IsKeyboardFocusWithin || Panes.Any(p => p.Editor.IsKeyboardFocusWithin)) && CodeTarget().Path is not null;

    private IEnumerable<PaletteCommand> CodeCommands()
    {
        var group = Loc.T("Code");
        yield return new("boo.definition", Loc.T("Go to definition"), group, () => _ = GoToDefinitionAsync(), Sc("boo.definition", "F12"),
            Loc.T("definition declaration go jump implementation f12"), () => HasCode);
        yield return new("boo.references", Loc.T("Find all references"), group, () => _ = FindReferencesAsync(), Sc("boo.references", Loc.T("Shift+F12")),
            Loc.T("references usages where used"), () => HasCode);
        yield return new("boo.renameSymbol", Loc.T("Rename symbol across the project"), group, StartRenameSymbol, Sc("boo.renameSymbol", "F2"),
            Loc.T("rename refactor variable"), InCodeEditor);
        yield return new("boo.format", Loc.T("Format document"), group, () => _ = FormatDocumentAsync(), Sc("boo.format", Loc.T("Shift+Alt+F")),
            Loc.T("format indent prettier tidy"), () => HasCode);
        yield return new("boo.formatOnSave", _vm.Settings.Current.FormatOnSave ? Loc.T("Format on save: turn off") : Loc.T("Format on save: turn on"), group,
            () => SaveSettings(x => x.FormatOnSave = !x.FormatOnSave), Sc("boo.formatOnSave"), Loc.T("format save automatic prettier"));
        yield return new("boo.checkOnSave", _vm.Settings.Current.CheckOnSave ? Loc.T("Find errors on save (build): turn off") : Loc.T("Find errors on save (build): turn on"), group,
            () => SaveSettings(x => x.CheckOnSave = !x.CheckOnSave), Sc("boo.checkOnSave"), Loc.T("build errors save check compile razor"));
        yield return new("boo.comment", Loc.T("Toggle line comment"), group, () => CodeTarget().Assist?.ToggleComment(), Sc("boo.comment", "Ctrl+/"),
            Loc.T("comment uncomment"), InCodeEditor);
        yield return new("boo.problems", Loc.T("Errors: the code's errors and warnings"), group, ShowProblems, Sc("boo.problems", Loc.T("Ctrl+Shift+M")),
            Loc.T("errors warnings problems diagnostics"));
        yield return new("boo.foldAll", Loc.T("Fold all blocks"), group, () => CodeTarget().Assist?.FoldAll(true), Sc("boo.foldAll"),
            Loc.T("fold collapse"), () => HasCode);
        yield return new("boo.unfoldAll", Loc.T("Unfold all blocks"), group, () => CodeTarget().Assist?.FoldAll(false), Sc("boo.unfoldAll"),
            Loc.T("unfold expand"), () => HasCode);
    }

#if DEBUG
    // diagnostics: what the server sent
    internal IEnumerable<string> DevDiagnostics() =>
        _vm.Lsp.AllDiagnostics.SelectMany(kv => kv.Value.Select(d => $"{Rel(kv.Key)}:{d.Range.StartLine + 1}:{d.Range.StartChar} [{d.Severity}] {d.Message.Split('\n')[0]}"))
            .DefaultIfEmpty("(none)")
            .Append("notifications: " + string.Join(", ", LspClient.DevNotifications.Select(kv => $"{kv.Key}={kv.Value}")))
            .Append("open in LSP: " + (_vm.ActiveDocument is { } d && _vm.Lsp.IsOpen(d.FullPath)))
            .Append("last: " + LspClient.DevLastDiagnostics)
            .Append("capabilities: " + (_vm.ActiveDocument is { } doc && _vm.Lsp.ClientForAsync(doc.FullPath) is { IsCompletedSuccessfully: true, Result: { } cl }
                ? string.Join(",", cl.ServerCapabilities?.Select(kv => kv.Key) ?? []) + " · diag=" + cl.ServerCapabilities?["diagnosticProvider"]?.ToJsonString() : "?"));
    internal async Task<string> DevCode(string what)
    {
        var parts = what.Split(' ', 2);
        switch (parts[0])
        {
            case "definition":
                try { await GoToDefinitionAsync(); }
                catch (Exception ex) { return "ERROR " + ex; }
                await Task.Delay(400);
                break;
            case "find-decl":
            {
                var (_, w) = WordAt(Editor.Document, Editor.CaretOffset);
                var path = CodeTarget().Path!;
                try { return string.Join(" | ", (await Task.Run(() => FindDeclaration(path, w, Editor.TextArea.Caret.Line - 1))).Select(l => $"{Rel(l.Path)}:{l.Range.StartLine + 1}")) + " «" + w + "»"; }
                catch (Exception ex) { return "ERROR " + ex.Message; }
            }
            case "card": // card word: the type card for that word (the first time it appears in the open file)
            {
                int at = Editor.Document.Text.IndexOf(parts[1], StringComparison.Ordinal);
                if (at < 0) return "not there";
                var card = await TypeCardAtAsync(Editor.Document, at, CodeTarget().Path!);
                if (card is null) return "no card";
                Editor.TextArea.Caret.Offset = at;
                Editor.ScrollTo(Editor.TextArea.Caret.Line, 1);
                ShowTypeCard(Editor, card.Value.Info, card.Value.Label, null);
                if (_typePopup is not null) { _typePopup.Placement = PlacementMode.Bottom; _typePopup.PlacementRectangle = new Rect(Editor.TextArea.TextView.GetVisualPosition(Editor.TextArea.Caret.Position, ICSharpCode.AvalonEdit.Rendering.VisualYPosition.LineBottom) - Editor.TextArea.TextView.ScrollOffset, new Size(1, 1)); }
                var i = card.Value.Info;
                return $"{card.Value.Label} → {i.Kind} {i.Name} ({Rel(i.Path)}:{i.Line + 1}) : " + string.Join(", ", i.Members.Select(m => $"{m.Name}:{m.Type}{(m.From is null ? "" : "@" + m.From)}"));
            }
            case "bar": // bar undo|redo|save|all: clicks that button in the top bar
                UpdateQuickBar();
                var bb = parts[1] switch { "undo" => UndoButton, "redo" => RedoButton, "save" => SaveButton, _ => SaveAllButton };
                if (!bb.IsEnabled) return "off";
                bb.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                return "clicked · unsaved: " + _vm.Documents.Count(d => !d.IsDiff && d.IsDirty);
            case "save": return _vm.ActiveDocument is { } sd && _vm.TrySave(sd) ? "saved" : "no";
            case "check-status": return _checkDetail + " · pending " + _autoCheckPending.Count + " · " + _checkingProject;
            case "references": _ = FindReferencesAsync(); break;
            case "format": _ = FormatDocumentAsync(); break;
            case "comment": CodeTarget().Assist?.ToggleComment(); break;
            case "problems": ShowProblems(); break;
            case "fold": CodeTarget().Assist?.FoldAll(true); break;
            case "cursor":
                var p = parts[1].Split(':');
                Editor.TextArea.Caret.Line = int.Parse(p[0]);
                Editor.TextArea.Caret.Column = int.Parse(p[1]);
                Editor.Focus();
                break;
            case "rename": _ = RenameSymbolAsync(Editor, CodeTarget().Path!, Editor.CaretOffset, WordAt(Editor.Document, Editor.CaretOffset).Word, parts[1]); break;
            case "type": Editor.TextArea.PerformTextInput(parts[1].Replace("\\n", "\n")); break;
            case "breakpoints": return string.Join(", ", _breakpoints.SelectMany(kv => kv.Value.Select(l => System.IO.Path.GetFileName(kv.Key) + ":" + l + (_bpConditions.TryGetValue((kv.Key, l), out var c) ? "?" + c : ""))));
            case "tab": return "expanded=" + (CodeTarget().Assist?.DevExpand() ?? false) + " → " + Editor.Document.GetText(Editor.Document.GetLineByNumber(Math.Max(1, Editor.TextArea.Caret.Line - 3)).Offset,
                Math.Min(Editor.Document.TextLength, Editor.Document.GetLineByNumber(Math.Min(Editor.Document.LineCount, Editor.TextArea.Caret.Line + 4)).EndOffset) - Editor.Document.GetLineByNumber(Math.Max(1, Editor.TextArea.Caret.Line - 3)).Offset).Replace("\r", "");
            case "text": return Editor.Document.Text.Replace("\r", "");
        }
        return $"{_vm.ActiveDocument?.FileName} line {Editor.TextArea.Caret.Line}:{Editor.TextArea.Caret.Column}";
    }
#endif
}
