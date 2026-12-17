using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Boo.Workspace;

public partial class WorkspaceWindow : Window
{
    private readonly WorkspaceViewModel _vm;

    // ───── Chat only (the Home one, without a project) ─────

    /// <summary>
    /// No tree, editor or tools: just the chat, centred and at a comfortable reading width (at most ~900 px,
    /// so lines don't become endless on a wide screen).
    /// </summary>
    private void ChatOnlyLayout()
    {
        var columns = Layout.ColumnDefinitions;
        for (int i = 0; i < 4; i++) { columns[i].MinWidth = 0; columns[i].Width = new GridLength(0); }
        ChatColumn.MinWidth = 0;
        ChatColumn.Width = new GridLength(1, GridUnitType.Star);
        foreach (UIElement child in Layout.Children)
        {
            if (System.Windows.Controls.Grid.GetColumn(child) < 4) { child.Visibility = Visibility.Collapsed; continue; }
            switch (child)
            {
                // The chat card's background becomes the whole window's: no column floating in the void
                case System.Windows.Controls.Border card:
                    card.Margin = new Thickness(0);
                    card.CornerRadius = new CornerRadius(0);
                    card.Effect = null;
                    break;
                // The conversation, centred and at a comfortable reading width (stretched with a cap: WPF centres it)
                case FrameworkElement chat:
                    chat.MaxWidth = 820;
                    chat.Margin = new Thickness(20, 14, 20, 16);
                    break;
            }
        }
        if (Embedded)
        {
            // Inside Home: no borders, no menu bar or taskbar entry; the Home window places and moves it.
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            WindowState = WindowState.Normal;
            WindowStartupLocation = WindowStartupLocation.Manual;
            MinWidth = MinHeight = 0;
            MenuBarRow.Visibility = Visibility.Collapsed;
            EmbeddedSidePanel();
            SourceInitialized += (_, _) =>
            {
                // Square corners: it's a piece of the other window, not a standalone window.
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                int square = 1; // DWMWCP_DONOTROUND
                DwmSetWindowAttribute(hwnd, 33, ref square, sizeof(int));
            };
        }
        else
        {
            // A chat window, not a project one: normal size and centred, not maximised
            var area = SystemParameters.WorkArea;
            WindowState = WindowState.Normal;
            MinWidth = 560;
            Width = Math.Min(1000, area.Width * 0.9);
            Height = Math.Min(880, area.Height * 0.92);
        }
        // No project: the empty chat doesn't talk about projects or changed files
        ChatEmptyTitle.Text = Loc.T("How can I help?");
        ChatEmptyHow.Visibility = Visibility.Collapsed;
        ChatEmptyTitle.FontSize = 26;
        ChatEmptyFiles.Text = Loc.T("Ask a question or choose an example to edit.");
        ChatExamples.Visibility = ChatInput.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ChatExample_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string prompt } || ChatInput.Text.Length != 0) return;
        ChatInput.SetCurrentValue(System.Windows.Controls.TextBox.TextProperty, prompt + Environment.NewLine);
        ChatInput.Focus();
        ChatInput.CaretIndex = ChatInput.Text.Length;
    }

    /// <summary>
    /// Inside Home: the conversation on the left and, on the right, a column with the AI (picker and buttons) and the
    /// conversation history always visible (instead of the button that opened it in a dropdown).
    /// </summary>
    private void EmbeddedSidePanel()
    {
        var chatPanel = Layout.Children.OfType<System.Windows.Controls.DockPanel>().First(d => System.Windows.Controls.Grid.GetColumn(d) == 4);
        var header = chatPanel.Children.OfType<System.Windows.Controls.StackPanel>().First(); // the AI picker and its buttons
        chatPanel.Children.Remove(header);
        header.Margin = new Thickness(14, 18, 14, 6);
        if (header.Children.OfType<System.Windows.Controls.DockPanel>().FirstOrDefault() is { } row
            && row.Children.OfType<System.Windows.Controls.StackPanel>().FirstOrDefault() is { } icons)
        {
            // Narrow column: the picker on top, full width; the buttons below.
            System.Windows.Controls.DockPanel.SetDock(icons, System.Windows.Controls.Dock.Bottom);
            icons.Margin = new Thickness(0, 10, 0, 4);
            NewChatAction.Style = (Style)FindResource("GhostButton");
            NewChatAction.Content = "+  " + Loc.T("New chat");
            NewChatAction.Width = 136;
            NewChatAction.SetResourceReference(ForegroundProperty, "Text");
            NewChatAction.Margin = new Thickness(0, 0, 8, 0);
            icons.HorizontalAlignment = HorizontalAlignment.Left;
        }
        // Less air around: the chat already has its own spot in the window.
        chatPanel.Margin = new Thickness(4, 8, 4, 2);
        foreach (var part in chatPanel.Children.OfType<FrameworkElement>())
            if (System.Windows.Controls.DockPanel.GetDock(part) == System.Windows.Controls.Dock.Bottom) part.Margin = new Thickness(10, 4, 10, 10); // the input

        // The history: what was in the dropdown, fixed in the column.
        var history = (System.Windows.Controls.Border)HistoryPopup.Child;
        HistoryPopup.Child = null;
        history.Width = double.NaN;
        history.MaxHeight = double.PositiveInfinity;
        history.Margin = new Thickness(6, 4, 6, 10);
        history.Padding = new Thickness(0);
        history.Effect = null;
        history.BorderThickness = new Thickness(0);
        history.Background = Brushes.Transparent;
        HistoryButton.Visibility = Visibility.Collapsed;
        System.Windows.Data.BindingOperations.ClearBinding(HistoryPopup, System.Windows.Controls.Primitives.Popup.IsOpenProperty);
        HistoryEmpty.Text = Loc.T("Your conversations will appear here.");
        HistorySearch.Visibility = Visibility.Visible;
        var view = new System.Windows.Data.ListCollectionView(_vm.History);
        HistoryRows.ItemsSource = view;
        view.Filter = value => value is HistoryItem item &&
            (item.Title.Contains(HistoryFilter.Text.Trim(), StringComparison.OrdinalIgnoreCase) ||
             item.Provider.Contains(HistoryFilter.Text.Trim(), StringComparison.OrdinalIgnoreCase));
        void UpdateEmpty() => HistoryNoMatches.Visibility = view.IsEmpty && _vm.History.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
        HistoryFilter.TextChanged += (_, _) => { view.Refresh(); UpdateEmpty(); };
        HistoryFilter.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { HistoryFilter.Clear(); ChatInput.Focus(); e.Handled = true; }
            else if (e.Key == Key.Enter && view.Count > 0)
            {
                _vm.OpenConversationCommand.Execute((HistoryItem)view.GetItemAt(0));
                ChatInput.Focus();
                e.Handled = true;
            }
        };
        ClearHistoryFilter.Click += (_, _) => { HistoryFilter.Clear(); HistoryFilter.Focus(); };
        ((INotifyCollectionChanged)view).CollectionChanged += (_, _) => UpdateEmpty();

        var side = new System.Windows.Controls.DockPanel();
        System.Windows.Controls.DockPanel.SetDock(header, System.Windows.Controls.Dock.Top);
        side.Children.Add(header);
        side.Children.Add(history);
        var column = new System.Windows.Controls.Border { Child = side, BorderThickness = new Thickness(1, 0, 0, 0) };
        column.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "Rail");
        column.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "Line");
        Layout.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(320) });
        System.Windows.Controls.Grid.SetColumn(column, Layout.ColumnDefinitions.Count - 1);
        Layout.Children.Add(column);
    }

    // ───── The account, top right (like on Home, bottom left) ─────

    private void OnAccountChanged() => Dispatcher.InvokeAsync(ShowAccount);

    /// <summary>«Sign in», or your email with its initial. If BooSight doesn't ship accounts, it doesn't show.</summary>
    private void ShowAccount()
    {
        var a = Services.Accounts.Current;
        AccountButton.Visibility = a is null ? Visibility.Collapsed : Visibility.Visible;
        if (a is null) return;
        // Signed in: your email and its initial; the plan, on hover. Signed out: «Sign in».
        var email = a.SignedIn ? a.Email : null;
        AccountText.Text = email ?? Loc.T("Sign in");
        AccountInitial.Text = string.IsNullOrEmpty(email) ? "" : char.ToUpperInvariant(email[0]).ToString();
        AccountAvatar.Visibility = email is null ? Visibility.Collapsed : Visibility.Visible;
        AccountIcon.Visibility = email is null ? Visibility.Visible : Visibility.Collapsed;
        AccountButton.ToolTip = email is null ? null
            : a.Plan == Boo.Extensibility.Plan.Free ? Loc.T("Free plan") : Loc.F("{0} plan", a.Plan);
    }

    private void Account_Click(object sender, RoutedEventArgs e) => Views.AccountWindow.Open(this);
    private void Feedback_Click(object sender, RoutedEventArgs e) => Views.FeedbackDialog.Open(this, (sender as FrameworkElement)?.Tag as string);

    private void About_Click(object sender, RoutedEventArgs e) => OpenSettings("about");

    /// <summary>Embedded in the Home window (the «Chat with the AI»): no borders or menu bar.</summary>
    public bool Embedded { get; }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Language servers already reinstalled from the notice (in this BooSight session).</summary>
    private static readonly HashSet<string> ReinstalledServers = [];

    public WorkspaceWindow(WorkspaceViewModel vm, bool embedded = false)
    {
        Embedded = embedded;
        if (!embedded && Application.Current.MainWindow is MainWindow home)
            Closed += (_, _) => home.ProjectClosed();
        var built = Services.Perf.Now;            // the model (tree, session, tasks) is ready
        InitializeComponent();
        var parsed = Services.Perf.Now;           // the window (XAML) too
        DataContext = _vm = vm;
        long shown = 0, laid = 0;
        SourceInitialized += (_, _) => shown = Services.Perf.Now;
        Loaded += (_, _) => laid = Services.Perf.Now;
        ContentRendered += (_, _) =>
        {
            // If an event didn't arrive (or arrived before subscribing), its milestone is 0 and huge negative times showed up.
            if (shown <= 0) shown = parsed;
            if (laid <= 0) laid = shown;
            Services.Perf.Note(
            Loc.F("abrir proyecto {0}: {1} ms (modelo {2}, ventana {3}, ", vm.ProjectName, Services.Perf.Now - vm.OpenedAt, built - vm.OpenedAt, parsed - built) +
            Loc.F("prepare {0}, measure and arrange {1}, paint {2})", shown - parsed, laid - shown, Services.Perf.Now - laid));
        };
        vm.ServersStarted += OnServersStarted; // the AI started the application: open it in the browser

        // Editor look that can't be set in XAML.
        Editor.Options.HighlightCurrentLine = true;
        Editor.Options.EnableHyperlinks = false;
        Editor.Options.ConvertTabsToSpaces = true;
        Editor.TextArea.SelectionForeground = null;
        Editor.TextArea.SelectionBorder = null;
        Editor.TextArea.TextView.CurrentLineBorder = new Pen(Brushes.Transparent, 0);
        ShapeGutter();
        ApplyEditorTheme();
        Editor.TextArea.Caret.PositionChanged += (_, _) => UpdateCaretText();
        Editor.DocumentChanged += (_, _) => UpdateCaretText();
        Themes.ThemeManager.Changed += OnThemeChanged;
        Closed += (_, _) => Themes.ThemeManager.Changed -= OnThemeChanged;
        ShowAccount();
        Services.Accounts.Changed += OnAccountChanged;
        Closed += (_, _) => Services.Accounts.Changed -= OnAccountChanged;
        AddTaskToEditorMenu();
        ToolsPanel.Attach(_vm, this);
        BrowserPanel.Attach(_vm, this);
        Closed += (_, _) => { BooBrowsers.Unregister(BrowserPanel); BrowserPanel.Shutdown(); }; // release WebView2 here (otherwise its finaliser closes BooSight)
        Controls.MarkdownView.PathClicked += OnMarkdownPath;
        Closed += (_, _) => Controls.MarkdownView.PathClicked -= OnMarkdownPath;
        Loaded += (_, _) => ApplyChatWidth();
        UpdateToolsVisibility();

        _completion = new Completion.CompletionController(Editor, _vm.Lsp, _vm.Words);
        // An installed language server that doesn't start: say so and offer to reinstall it (basic autocompletion continues).
        _vm.Lsp.ServerFailed += (server, error) => Services.Troubles.Report(
            // It was already reinstalled and it's still the same: reinstalling again won't fix it. Say so and offer to copy the details.
            ReinstalledServers.Contains(server.Name)
            ? new Services.Trouble("lsp-" + server.Name,
                Loc.F("Smart autocomplete ({0}) still doesn't start even though it's reinstalled: it's not the installation. See the technical details.", server.Name),
                Loc.T("Copy the details"), _ =>
                {
                    try { Clipboard.SetText($"{server.Name}: {error}"); } catch { }
                    return Task.FromResult<string?>(Loc.T("Copied."));
                }) { Detail = error }
            : new Services.Trouble("lsp-" + server.Name,
            Loc.F("Smart autocomplete ({0}) didn't start; meanwhile, you have the basic one.", server.Name), Loc.T("Reinstall it"), async _ =>
            {
                ReinstalledServers.Add(server.Name);
                await Ai.AgentInstaller.RunInTerminalAsync(Loc.F("Reinstall {0}", server.Name), Lsp.LanguageServers.InstallScript(server));
                Lsp.LanguageServers.ForgetMissing(); // already installed: look again now
                await Dispatcher.InvokeAsync(() => { if (_uiLang is { } l) _vm.OpenInLsp(l); });
                return null;
            }) { Detail = error });
        _changeMarks = new ChangeMarks(Editor);
        _indentGuides = new IndentGuides(Editor); // indent lines, like in VS Code
        // «Blame of the why»: yellow dot in the margin where there's an explained decision; on hover, its why.
        _whyMarks = new WhyMarks(Editor, () => _vm.Store.Items,
            e => (Application.Current.MainWindow?.DataContext as ViewModels.MainViewModel)?.ShowExplanation(e.Id));
        if (vm.IsGeneralChat) ChatOnlyLayout();
        InitHabits(); // Ctrl+K palette, Vim, your shortcuts and the editor the way you had it
        InitSearch(); // Ctrl+F in the file, Ctrl+Shift+F in the project
        InitTokens(); // «Context 34%» of the Claude Code session, and the notice past 50%
        InitTerminalTab(); // Tab inside the terminal = autocomplete (not jump to another control)
        InitTabs(); // the tab bar: wheel, middle click, Ctrl+Tab, each tab's cursor
        InitRun(); // «Run» in the panel: the folder's projects and their language
        InitSplit(); // two editors at once: drag a tab to one side
        InitQuickBar(); // undo, redo, save, save all (next to the menu)
        InitNavHistory(); // Ctrl+Alt+← / Ctrl+Alt+→: go back to where you were
        InitAutoCheck(); // when saving a .razor/.cs, build its project in the background and underline the errors
        InitCodeIntel(); // errores, F12, referencias, renombrar, formatear, comentar, plegar
        InitGit(); // branch and changes at the bottom, commit, who changed this line?
        InitTrust(); // a folder you haven't trusted opens in restricted mode: ask once
        _vm.Store.ExplanationAdded += OnWhyChanged;
        _vm.Store.ExplanationUpdated += OnWhyChanged;
        Closed += (_, _) => { _vm.Store.ExplanationAdded -= OnWhyChanged; _vm.Store.ExplanationUpdated -= OnWhyChanged; };
        Loaded += (_, _) => UpdateDecisionDocs(); // on opening, in case explanations arrived while the project was closed
        Closed += (_, _) =>
        {
            _ = _vm.Lsp.DisposeAsync().AsTask(); // closes the language servers
            StopTerminal();                        // and the built-in terminal, with whatever it was running
            _vm.Detach();
            _busyTimer.Stop();
        };
        _busyTimer.Tick += (_, _) => BusyTick();
        // Minimised, the built-in browser uses the minimum; on return, as it was.
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) BrowserPanel.Rest();
            else if (BrowserPanel.Visibility == Visibility.Visible) BrowserPanel.Wake();
        };

        // «While you were away»: you're away when BooSight is behind or the PC has been untouched for a few minutes; on return, the summary.
        Deactivated += (_, _) => _awaySince ??= DateTimeOffset.Now;
        Activated += (_, _) => { CheckReturn(); _vm.RefreshFromDisk(); };
        _awayTimer.Tick += (_, _) =>
        {
            var idle = IdleTime.Current;
            if (idle >= AwayAfter) _awaySince ??= DateTimeOffset.Now - idle;
            else if (idle < TimeSpan.FromSeconds(10) && IsActive) CheckReturn();
        };
        _awayTimer.Start();
        Closed += (_, _) => _awayTimer.Stop();
        // Claude Code stays open between messages: when the project closes it closes too, with whatever it had in the background.
        Closed += (_, _) => _vm.CloseProvider();
        // This window's «wasn't saved» notices: there's no longer a document to save again.
        Closed += (_, _) => { foreach (var d in _vm.Documents) Services.Troubles.Resolve("save:" + d.FullPath); };
        _vm.ScrollToRequested += item => Dispatcher.BeginInvoke(() =>
        {
            if (ChatList.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement el)
            {
                el.BringIntoView();
                Controls.Motion.Enter(el, 6, 300);
            }
        }, DispatcherPriority.Loaded);
        _vm.PhonePreviewRequested += async () =>
        {
            OpenBrowser();
            await BrowserPanel.SetDeviceAsync("iphone", false);
        };

        _vm.GetSelection = () =>
        {
            if (Editor.Document is null || Editor.SelectionLength == 0) return null;
            int from = Editor.Document.GetLineByOffset(Editor.SelectionStart).LineNumber;
            int to = Editor.Document.GetLineByOffset(Editor.SelectionStart + Editor.SelectionLength).LineNumber;
            return (from, to, Editor.SelectedText);
        };
        // The checkbox below says which lines the AI will see («With Orders.cs · lines 3–7»)
        Editor.TextArea.SelectionChanged += (_, _) =>
            _vm.RefreshContextLabel(_vm.GetSelection?.Invoke() is { } sel ? (sel.FromLine, sel.ToLine) : null);
        _vm.RefreshContextLabel();

        _vm.PropertyChanged += OnVmPropertyChanged;
        _vm.Chat.CollectionChanged += OnChatChanged;
        _vm.AgentCommand += OnAgentCommand;
        UpdateChatEmpty();
        // The saved session may bring open tabs: show the active one from the start.
        OnVmPropertyChanged(_vm, new PropertyChangedEventArgs(nameof(WorkspaceViewModel.ActiveDocument)));
        Loaded += async (_, _) =>
        {
            ChatInput.Focus();
            // A restored conversation opens at the end: the latest part is what you want to continue.
            _ = Dispatcher.BeginInvoke(ChatScroll.ScrollToEnd, DispatcherPriority.ContextIdle);
            await _vm.LoadProvidersAsync();
        };
    }

    /// <summary>
    /// The wheel always scrolls the conversation. Messages are TextBox/RichTextBox and each one brings its own
    /// ScrollViewer, which kept the wheel even when it had nothing to scroll.
    /// </summary>
    private void ChatScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        ChatScroll.ScrollToVerticalOffset(ChatScroll.VerticalOffset - e.Delta / 2.5);
        e.Handled = true;
    }


    /// <summary>
    /// Line numbers margin: room on the left, numbers right-aligned and, instead of
    /// AvalonEdit's dotted line, a clean gap between the numbers and the code.
    /// </summary>
    private void ShapeGutter()
    {
        foreach (var m in Editor.TextArea.LeftMargins)
        {
            if (m is ICSharpCode.AvalonEdit.Editing.LineNumberMargin numbers)
                numbers.Margin = new Thickness(4, 0, 0, 0); // the why dot goes to its left (WhyMarks)
            else if (ICSharpCode.AvalonEdit.Editing.DottedLineMargin.IsDottedLineMargin(m) && m is FrameworkElement dotted)
            {
                dotted.Visibility = Visibility.Hidden;          // takes space but isn't painted
                dotted.Margin = new Thickness(8, 0, 10, 0);     // 18 px gap to the code
            }
        }
    }

    /// <summary>Where the cursor is, in the status bar («Line 12, col. 4»).</summary>
    private void UpdateCaretText()
    {
        var caret = Editor.TextArea.Caret;
        CaretText.Text = Editor.Document is null ? "" : Loc.F("Line {0}, col. {1}", caret.Line, caret.Column);
    }

    /// <summary>Editor colours AvalonEdit doesn't take from resources: selection, cursor and current line.</summary>
    private void ApplyEditorTheme()
    {
        Color C(string key, Color fallback) => TryFindResource(key) is Color c ? c : fallback;
        Editor.TextArea.SelectionBrush = new SolidColorBrush(C("EditorSelectionColor", Color.FromArgb(0x66, 0xF2, 0xD5, 0x41)));
        Editor.TextArea.Caret.CaretBrush = new SolidColorBrush(C("EditorCaretColor", Color.FromRgb(0xF2, 0xD5, 0x41)));
        Editor.TextArea.TextView.CurrentLineBackground = new SolidColorBrush(C("EditorCurrentLineColor", Color.FromRgb(0x12, 0x1A, 0x2A)));
    }

    private void OnThemeChanged()
    {
        ApplyEditorTheme();
        ApplySplitEditorSettings();
        // Syntax colours depend on whether the background is light or dark.
        foreach (var doc in _vm.Documents) doc.RefreshHighlighting();
        foreach (var term in AllTerminalControls()) term.Theme = TerminalTheme(); // the terminals change colours too
    }

    // ───────────── While the AI works: changing words and time ─────────────

    /// <summary>What the AI is «doing» while it thinks, like in Claude Code («Pondering…»), BooSight style.</summary>
    private static readonly string[] BusyVerbs =
    [
        Loc.T("pondering"), Loc.T("mulling"), Loc.T("chewing on it"), Loc.T("scheming"), Loc.T("plotting"), Loc.T("meditating"), Loc.T("untangling"),
        Loc.T("connecting ideas"), Loc.T("cooking"), Loc.T("ghosting around"), Loc.T("connecting the dots"), Loc.T("going over the code"), Loc.T("mulling it over"),
        Loc.T("conjuring"), Loc.T("investigating"), Loc.T("polishing"), Loc.T("hovering over the code"), Loc.T("fine-tuning"), Loc.T("tinkering"), Loc.T("sorting out ideas"),
    ];

    private readonly System.Windows.Threading.DispatcherTimer _busyTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime _busyStarted;
    private int _busyVerb;

    private void StartBusy()
    {
        _busyStarted = DateTime.Now;
        _busyVerb = Random.Shared.Next(BusyVerbs.Length);
        SetBusyVerb(animate: false);
        BusyElapsed.Text = "";
        _busyTimer.Start();
    }

    private void BusyTick()
    {
        var secs = (int)(DateTime.Now - _busyStarted).TotalSeconds;
        BusyElapsed.Text = secs < 60 ? $"{secs} s" : Loc.F("{0} min {1:00} s", secs / 60, secs % 60);
        if (secs > 0 && secs % 3 == 0)
        {
            _busyVerb = (_busyVerb + 1 + Random.Shared.Next(BusyVerbs.Length - 1)) % BusyVerbs.Length; // never repeats the previous one
            SetBusyVerb(animate: true);
        }
    }

    private void SetBusyVerb(bool animate)
    {
        BusyText.Text = Loc.F("{0} is {1}…", _vm.SelectedProvider?.Name ?? Loc.T("The AI"), BusyVerbs[_busyVerb]);
        // Short fade when changing words (with reduced motion, it just changes).
        if (animate && !Controls.GhostView.ReduceMotion)
            BusyText.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new System.Windows.Media.Animation.QuinticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut },
            });
    }

    /// <summary>The screen reader (Narrator, NVDA…) says it without moving focus.</summary>
    internal void Announce(string text, bool important = false)
    {
        try
        {
            var target = (UIElement?)ChatInput ?? this;
            var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.FromElement(target)
                       ?? System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(target);
            peer?.RaiseNotificationEvent(System.Windows.Automation.AutomationNotificationKind.Other,
                important ? System.Windows.Automation.AutomationNotificationProcessing.ImportantMostRecent : System.Windows.Automation.AutomationNotificationProcessing.MostRecent,
                text, "boosight");
        }
        catch (Exception ex) { Services.BooLog.Error("announce to the screen reader", ex); }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Embedded && e.PropertyName == nameof(WorkspaceViewModel.IsHistoryOpen) && _vm.IsHistoryOpen)
        {
            _vm.IsHistoryOpen = false;
            Dispatcher.InvokeAsync(() => { HistoryFilter.Focus(); HistoryFilter.SelectAll(); }, DispatcherPriority.Input);
        }
        if (e.PropertyName == nameof(WorkspaceViewModel.IsBusy))
        {
            var ai = _vm.SelectedProvider?.Name ?? Loc.T("The AI");
            if (_vm.IsBusy) { StartBusy(); _agentTurnStarted = true; EnsureAgentsTab(); Announce(Loc.F("{0} is working", ai)); }
            else
            {
                _busyTimer.Stop();
                Announce(Loc.F("{0} has finished", ai));
                // «Send» or «Stop» hide when switching: if the keyboard was on one of them, it goes back to the chat box.
                if (Keyboard.FocusedElement is not UIElement { IsVisible: true }) ChatInput.Focus();
            }
            return;
        }
        if (e.PropertyName != nameof(WorkspaceViewModel.ActiveDocument)) return;
        var doc = _vm.ActiveDocument;
        OnTabShown(doc);
        if (doc is not null) _toolsOpen = _browserOpen = false; // opening or switching file goes back to the code
        UpdateToolsVisibility();
        Editor.Visibility = doc is { IsDiff: false } ? Visibility.Visible : Visibility.Collapsed;
        DiffPanel.Visibility = doc is { IsDiff: true } ? Visibility.Visible : Visibility.Collapsed;
        UpdateMdPreview();

        var lang = doc is { IsDiff: false } ? Completion.Languages.Detect(doc.FullPath) : null;
        _completion?.SetDocument(doc is { IsDiff: false } ? doc.FullPath : null, lang);
        UpdateLanguageUi(lang);

        // Change marks (green/red) for the active document; repainted if what it's compared with changes.
        if (_marksDoc is not null) _marksDoc.PropertyChanged -= OnMarksDocChanged;
        _marksDoc = doc is { IsDiff: false } ? doc : null;
        if (_marksDoc is not null) _marksDoc.PropertyChanged += OnMarksDocChanged;
        // The editor switches document via data binding: wait until it has it to compare.
        Dispatcher.BeginInvoke(() => _changeMarks?.SetBaseline(_marksDoc?.Baseline, _marksDoc?.BaselineAfter), DispatcherPriority.Background);
        var whyDoc = doc is { IsDiff: false } ? doc : null;
        var whyProject = whyDoc is null ? null : _vm.ProjectOf(whyDoc.FullPath);
        Dispatcher.BeginInvoke(() => _whyMarks?.SetDocument(whyDoc?.FullPath, whyProject?.Rel ?? whyDoc?.RelPath, whyProject?.Name ?? _vm.ProjectName),
            DispatcherPriority.Background);

        // Change view: opens at the first change (and goes back to it when switching from «whole file» to «changes only»).
        if (_diffDoc is not null) _diffDoc.PropertyChanged -= OnDiffDocChanged;
        _diffDoc = doc is { IsDiff: true } ? doc : null;
        if (_diffDoc is not null)
        {
            _diffDoc.PropertyChanged += OnDiffDocChanged;
            ScrollDiffToFirstChange();
        }
    }

    private EditorDocument? _diffDoc;

    // ───────────── Markdown preview ─────────────

    /// <summary>.md files open formatted; «Edit» (or Ctrl+Shift+V) goes back to the text. Applies to all of the window's .md files.</summary>
    private bool _mdPreview = true;
    /// <summary>The document being shown formatted (to repaint if it changes, e.g. when the AI edits it).</summary>
    private EditorDocument? _previewDoc;
    private bool _previewRefreshQueued;
    private const double MdPreviewWidth = 860; // comfortable reading lines even if the window is very wide

    private static bool IsMarkdown(EditorDocument? doc) =>
        doc is { IsDiff: false } && System.IO.Path.GetExtension(doc.FullPath).ToLowerInvariant() is ".md" or ".markdown";

    /// <summary>Shows the editor or the preview depending on the active document and the chosen mode.</summary>
    private void UpdateMdPreview()
    {
        var doc = _vm.ActiveDocument;
        bool md = IsMarkdown(doc);
        bool show = md && _mdPreview;

        if (_previewDoc?.Document is { } old) old.TextChanged -= OnPreviewTextChanged;
        _previewDoc = show ? doc : null;
        if (_previewDoc?.Document is { } current)
        {
            current.TextChanged += OnPreviewTextChanged;
            MdPreview.Markdown = current.Text;
            MdPreview.ScrollToHome();
        }

        MdPreviewPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Editor.Visibility = doc is { IsDiff: false } && !show ? Visibility.Visible : Visibility.Collapsed;
        MdPreviewButton.Visibility = md ? Visibility.Visible : Visibility.Collapsed;
        MdPreviewButton.Content = show ? Loc.T("Edit") : Loc.T("Preview");
        MdPreviewButton.ToolTip = show ? Loc.T("Back to the text to edit it (Ctrl+Shift+V)") : Loc.T("See the formatted Markdown (Ctrl+Shift+V)");
    }

    /// <summary>The .md changed (the AI edited it or it was reloaded): repainted once even if many changes arrive in a row.</summary>
    private void OnPreviewTextChanged(object? sender, EventArgs e)
    {
        if (_previewRefreshQueued) return;
        _previewRefreshQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _previewRefreshQueued = false;
            if (_previewDoc?.Document is { } d) MdPreview.Markdown = d.Text;
        }, DispatcherPriority.Background);
    }

    private void MdPreview_Click(object sender, RoutedEventArgs e) => ToggleMdPreview();

    private void ToggleMdPreview()
    {
        if (!IsMarkdown(_vm.ActiveDocument)) return;
        _mdPreview = !_mdPreview;
        UpdateMdPreview();
        if (!_mdPreview) Editor.Focus();
    }

    /// <summary>The text stays in a centred column of comfortable width; the scroll bar, at the edge.</summary>
    private void MdPreview_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double side = Math.Max(28, (e.NewSize.Width - MdPreviewWidth) / 2);
        MdPreview.Padding = new Thickness(side, 18, side, 24);
    }

    private void OnDiffDocChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditorDocument.Diff) && sender == _diffDoc) ScrollDiffToFirstChange();
    }

    private void ScrollDiffToFirstChange() => Dispatcher.BeginInvoke(() =>
    {
        if (_diffDoc?.Diff is not { Count: > 0 } lines) return;
        // A few lines above the change, to see it in context.
        int target = Math.Max(0, _diffDoc.FirstChange - 4);
        DiffList.ScrollIntoView(lines[^1]);
        DiffList.UpdateLayout();
        DiffList.ScrollIntoView(lines[target]);
    }, DispatcherPriority.Loaded);

    private ChangeMarks? _changeMarks;
    private WhyMarks? _whyMarks;
    private void OnWhyChanged(Models.Explanation e)
    {
        _whyMarks?.Refresh();
        UpdateDecisionDocs(e.Project);
    }

    private static readonly SemaphoreSlim AdrGate = new(1, 1);

    /// <summary>The ADRs in docs/decisiones (if the project has them turned on) are updated with each explanation.</summary>
    private void UpdateDecisionDocs(string? project = null)
    {
        var all = _vm.Store.Items.ToList();
        var targets = _vm.NamedRoots
            .Where(p => (project is null || string.Equals(p.Name, project, StringComparison.OrdinalIgnoreCase)) && Services.AdrWriter.IsEnabled(p.Root))
            .ToList();
        if (targets.Count == 0) return;
        _ = Task.Run(async () =>
        {
            // One write at a time: two explanations in a row mustn't hand out the same ADR number.
            await AdrGate.WaitAsync();
            try
            {
                foreach (var p in targets)
                {
                    try { Services.AdrWriter.Write(p.Root, p.Name, all); }
                    catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { } // retried with the next explanation
                }
            }
            finally { AdrGate.Release(); }
        });
    }
    private EditorDocument? _marksDoc;

    private void OnMarksDocChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EditorDocument.Baseline) or nameof(EditorDocument.BaselineAfter) or nameof(EditorDocument.BaselineLabel) && sender == _marksDoc)
        {
            _changeMarks?.SetBaseline(_marksDoc?.Baseline, _marksDoc?.BaselineAfter);
            UpdateLanguageUi(_uiLang);
        }
    }

    // ───────────── Autocompletion: language status and offer to install its server ─────────────

    private Completion.CompletionController? _completion;
    private readonly HashSet<string> _dismissedServers = [];
    private Completion.LanguageInfo? _uiLang;

    private void UpdateLanguageUi(Completion.LanguageInfo? lang)
    {
        _uiLang = lang;
        var server = lang is null ? null : Lsp.LanguageServers.For(lang.Id);
        bool installed = server is not null && Lsp.LanguageServers.Locate(server) is not null;

        // The bar shows with any file (line and column, Vim, «Seen»); only the text depends on the language.
        EditorStatus.Visibility = Visibility.Visible;
        EditorStatusText.Text = lang?.Name ?? "";
        EditorStatusText.ToolTip = lang is null ? null
            : (installed ? Loc.F("{0} · smart autocomplete ({1})", lang.Name, server!.Name)
            : Loc.F("{0} · basic autocomplete", lang.Name))
              + (_vm.ActiveDocument is { IsDiff: false, BaselineLabel: { } marks } ? $" · {marks}" : "");

        System.Windows.Automation.AutomationProperties.SetHelpText(EditorStatusText, EditorStatusText.ToolTip as string ?? "");
        bool offer = server is not null && !installed && !_dismissedServers.Contains(server.Name);
        LspOffer.Visibility = offer ? Visibility.Visible : Visibility.Collapsed;
        if (offer)
        {
            var missing = server!.Requires is not null && Ai.ProcessRunner.FindOnPath(server.Requires) is null;
            LspOfferText.Text = Loc.F("Smart autocomplete for {0}: install its language server ({1}).", lang!.Name, server.Name) +
                                (missing ? $" {server.RequiresHint}" : "");
            LspOfferInstall.IsEnabled = true;
        }
    }

    private async void LspOfferInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_uiLang is not { } lang || Lsp.LanguageServers.For(lang.Id) is not { } server) return;
        LspOfferInstall.IsEnabled = false;
        LspOfferText.Text = Loc.F("Installing {0} in the window that opened… When it finishes, press Enter in it.", server.Name);
        try
        {
            await Ai.AgentInstaller.RunInTerminalAsync(Loc.F("Install {0}", server.Name), Lsp.LanguageServers.InstallScript(server));
            Lsp.LanguageServers.ForgetMissing(); // already installed: look again now
        }
        catch (Exception ex)
        {
            LspOfferText.Text = Loc.F("Couldn't open the terminal: {0}.", Services.Doctor.Why(ex));
        }

        if (Lsp.LanguageServers.Locate(server) is not null) _vm.OpenInLsp(lang);
        UpdateLanguageUi(_uiLang);
    }

    private void LspOfferDismiss_Click(object sender, RoutedEventArgs e)
    {
        if (_uiLang is not null && Lsp.LanguageServers.For(_uiLang.Id) is { } server) _dismissedServers.Add(server.Name);
        LspOffer.Visibility = Visibility.Collapsed;
    }

    /// <summary>With no conversation (at most the initial notice), the chat shows the empty state with the ghost.</summary>
    private void UpdateChatEmpty()
    {
        bool empty = _vm.Chat.Count == 0 || (_vm.Chat.Count == 1 && _vm.Chat[0] is ChatMessage { Role: ChatRole.Info });
        ChatEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ChatScroll.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnChatChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UpdateChatEmpty();
        // For the screen reader: errors and permission questions are announced aloud when they arrive.
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is { } added)
            foreach (var item in added)
            {
                if (item is ChatMessage { Role: ChatRole.Error } err) Announce(Loc.F("Error: {0}", err.Text), important: true);
                else if (item is PermissionCard card) Announce(Loc.F("The AI asks for permission: {0}. {1}", card.Title, card.Subject), important: true);
            }
        // What arrives in the chat enters with a short slide (the AI writes it, not the keyboard).
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is { } items)
            Dispatcher.BeginInvoke(() =>
            {
                foreach (var item in items)
                    if (ChatList.ItemContainerGenerator.ContainerFromItem(item) is UIElement el) Controls.Motion.Enter(el, 6, 200);
            }, DispatcherPriority.Loaded);
        // Only if you were already at the bottom (or it's your message): if you're rereading something above, it doesn't take you to the end.
        bool atEnd = ChatScroll.VerticalOffset >= ChatScroll.ScrollableHeight - 40;
        bool mine = e.NewItems?.OfType<ChatMessage>().Any(m => m.Role == ChatRole.User) == true;
        if (atEnd || mine || e.Action == NotifyCollectionChangedAction.Reset)
            Dispatcher.BeginInvoke(ChatScroll.ScrollToEnd, DispatcherPriority.Background);
    }

    // With the mouse it opens on click (also if it was already selected and you closed its tab).
    // With the arrows only the selection moves, so a tab isn't opened for every file; Enter opens.
    private void FileTree_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // A click: in passing, in the preview tab (double click or Enter pins it).
        if ((e.OriginalSource as FrameworkElement)?.DataContext is FileNode { IsDirectory: false } node && node.IsSelected)
            _vm.OpenFilePreviewCommand.Execute(node);
    }

    private void FileTree_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_editingNode is not null) return; // typing a name: the keys belong to the field
        if (TreeKey(e)) { e.Handled = true; return; }
        if (e.Key != Key.Enter || FileTree.SelectedItem is not FileNode node) return;
        if (node.IsDirectory) node.IsExpanded = !node.IsExpanded;
        else _vm.OpenFileCommand.Execute(node);
        e.Handled = true;
    }

    // ───────────── Taskbar notice (Claude waits for permission) ─────────────

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FLASHWINFO info);

    /// <summary>If the window isn't in front, it flashes in the taskbar until you come back to it.</summary>
    private static readonly TimeSpan AwayAfter = TimeSpan.FromMinutes(3);
    private readonly DispatcherTimer _awayTimer = new() { Interval = TimeSpan.FromSeconds(20) };
    private DateTimeOffset? _awaySince;

    /// <summary>You're back: if you were away long enough, the summary of what happened.</summary>
    private void CheckReturn()
    {
        if (_awaySince is not { } since) return;
        _awaySince = null;
        if (DateTimeOffset.Now - since >= AwayAfter) _vm.ShowWhileAway(since);
    }

    private void AccessButton_Click(object sender, RoutedEventArgs e)
    {
        _vm.RefreshAccess();
        AccessPopup.IsOpen = !AccessPopup.IsOpen;
    }

    public void FlashIfInactive()
    {
        if (IsActive) return;
        var info = new FLASHWINFO
        {
            cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<FLASHWINFO>(),
            hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle,
            dwFlags = 2 | 12, // FLASHW_TRAY | FLASHW_TIMERNOFG: until the window comes to the foreground
        };
        if (info.hwnd != IntPtr.Zero) FlashWindowEx(ref info);
    }

    // ───────────── Images: paste and drag ─────────────

    /// <summary>Ctrl+V with an image (or image files) on the clipboard: it's attached instead of pasting text.</summary>
    private bool TryPasteImages()
    {
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList().Cast<string>().Where(Attachments.IsImage).ToList();
                if (files.Count > 0) return _vm.AddImages(files) > 0;
            }
            if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } image)
            {
                _vm.AddClipboardImage(image);
                return true;
            }
        }
        catch (System.Runtime.InteropServices.COMException) { /* portapapeles ocupado por otro programa */ }
        return false;
    }

    private static IReadOnlyList<string> DroppedImages(DragEventArgs e) =>
        e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files
            ? files.Where(Attachments.IsImage).ToList()
            : [];

    private void ChatInput_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (DroppedImages(e).Count == 0) return; // text or other files: the text box's normal behaviour
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void ChatInput_PreviewDrop(object sender, DragEventArgs e)
    {
        var images = DroppedImages(e);
        if (images.Count == 0) return;
        _vm.AddImages(images);
        e.Handled = true;
        ChatInput.Focus();
    }

    private void ChatInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && TryPasteImages())
        {
            e.Handled = true;
            return;
        }

        // With the commands menu open: arrows to choose, Tab/Enter to complete, Esc to close.
        if (CommandPopup.IsOpen && CommandList.Items.Count > 0)
        {
            switch (e.Key)
            {
                case Key.Down:
                    CommandList.SelectedIndex = (CommandList.SelectedIndex + 1) % CommandList.Items.Count;
                    CommandList.ScrollIntoView(CommandList.SelectedItem);
                    e.Handled = true;
                    return;
                case Key.Up:
                    CommandList.SelectedIndex = (CommandList.SelectedIndex - 1 + CommandList.Items.Count) % CommandList.Items.Count;
                    CommandList.ScrollIntoView(CommandList.SelectedItem);
                    e.Handled = true;
                    return;
                case Key.Escape:
                    CommandPopup.IsOpen = false;
                    e.Handled = true;
                    return;
                case Key.Tab:
                case Key.Enter when !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
                                    && CommandList.SelectedItem is Ai.SlashCommand sel
                                    && !string.Equals(ChatInput.Text.Trim(), sel.Display, StringComparison.OrdinalIgnoreCase):
                    AcceptCommand();
                    e.Handled = true;
                    return;
            }
        }

        // Enter sends; Shift+Enter inserts a line break.
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        e.Handled = true;
        CommandPopup.IsOpen = false;
        if (_vm.SendCommand.CanExecute(null)) _vm.SendCommand.Execute(null);
    }

    // ───────────── «/» commands menu ─────────────

    /// <summary>While the text is «/something» (no spaces), the matching commands are shown.</summary>
    private void ChatInput_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        var text = ChatInput.Text;
        if (_vm is null) return;
        if (_vm.IsGeneralChat && ChatExamples is not null)
            ChatExamples.Visibility = text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!text.StartsWith('/') || text.Contains(' ') || text.Contains('\n'))
        {
            CommandPopup.IsOpen = false;
            return;
        }

        var query = text[1..];
        var matches = _vm.AvailableCommands
            .Where(c => c.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || c.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(c => c.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToList();
        CommandList.ItemsSource = matches;
        CommandList.SelectedIndex = matches.Count > 0 ? 0 : -1;
        CommandPopup.IsOpen = matches.Count > 0;
    }

    private void CommandList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (CommandList.SelectedItem is not null) AcceptCommand();
    }

    private void AcceptCommand()
    {
        if (CommandList.SelectedItem is not Ai.SlashCommand cmd) return;
        CommandPopup.IsOpen = false;
        ChatInput.Text = cmd.Display + " ";
        ChatInput.CaretIndex = ChatInput.Text.Length;
        ChatInput.Focus();
    }

    // ───────────── Search among open files (files button next to the tabs, Ctrl+Alt+↓) ─────────────

    private DateTime _fileSearchClosedAt;

    private void FileSearchButton_Click(object sender, RoutedEventArgs e)
    {
        if ((DateTime.UtcNow - _fileSearchClosedAt).TotalMilliseconds < 250) return; // the click that closed it
        FileSearchPopup.IsOpen = !FileSearchPopup.IsOpen;
    }

    // ───────────── Chat width ─────────────

    /// <summary>
    /// The chat isn't just text: also code, paths and change cards. ~680 px gives comfortable paragraphs (~80 letters)
    /// and uncut paths. Automatic = 32% of the window between 440 and 680 px (2560 px → 680, 1920 → 614, laptop ≈ 480). If you drag it, it's remembered.
    /// </summary>
    private void ApplyChatWidth()
    {
        if (_vm.IsGeneralChat) return; // chat only: fills the window (see ChatOnlyLayout)
        double auto = Math.Clamp(ActualWidth * 0.32, 440, 680);
        double w = _vm.ChatWidth is { } saved ? Math.Clamp(saved, ChatColumn.MinWidth, Math.Max(ChatColumn.MinWidth, ActualWidth - 700)) : auto;
        ChatColumn.Width = new GridLength(w);
    }

    private void ChatSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) =>
        _vm.ChatWidth = Math.Round(ChatColumn.ActualWidth);

    // ───────────── Model and effort («Opus ▮▮▯▯▯» next to Send) ─────────────

    private DateTime _modelPopupClosedAt;

    private void ModelButton_Click(object sender, RoutedEventArgs e)
    {
        if ((DateTime.UtcNow - _modelPopupClosedAt).TotalMilliseconds < 250) return; // the click that closed it
        CustomModelBox.Clear();
        ModelError.Visibility = Visibility.Collapsed;
        ModelPopup.IsOpen = true;
    }

    private void CustomModel_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        UseModel_Click(sender, e);
    }

    private void UseModel_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.AddModel(CustomModelBox.Text.Trim())) ModelPopup.IsOpen = false;
        else ModelError.Visibility = Visibility.Visible;
    }

    private void ModelPopup_Closed(object? sender, EventArgs e) => _modelPopupClosedAt = DateTime.UtcNow;

    // ───────────── Tasks (button next to the open files search, Ctrl+Shift+T) ─────────────

    private (string Path, int Line)? _taskTarget;
    private DateTime _tasksClosedAt;
    private int? _editorMenuLine;

    private void TasksButton_Click(object sender, RoutedEventArgs e)
    {
        if ((DateTime.UtcNow - _tasksClosedAt).TotalMilliseconds < 250) return; // the click that closed it
        OpenTasks();
    }

    /// <summary>
    /// Opens the tasks panel. If a file is open it offers to link the task to its line
    /// (already ticked when coming from «Add task on this line»).
    /// </summary>
    public void OpenTasks(bool linkHere = false, int? line = null)
    {
        _taskTarget = null;
        if (_vm.ActiveDocument is { IsDiff: false } doc && Editor.Document is not null)
            _taskTarget = (doc.FullPath, Math.Clamp(line ?? Editor.TextArea.Caret.Line, 1, Editor.Document.LineCount));
        TaskLinkCheck.Visibility = _taskTarget is null ? Visibility.Collapsed : Visibility.Visible;
        TaskLinkCheck.Content = _taskTarget is { } t ? Loc.F("Link to {0}  ·  line {1}", System.IO.Path.GetFileName(t.Path), t.Line) : null;
        TaskLinkCheck.IsChecked = linkHere && _taskTarget is not null;
        if (TasksPopup.IsOpen) TaskInput.Focus();
        else TasksPopup.IsOpen = true;
    }

    private void TasksPopup_Opened(object sender, EventArgs e)
    {
        _ = _vm.RefreshCodeTodosAsync();
        Dispatcher.BeginInvoke(() => { TaskInput.Focus(); Keyboard.Focus(TaskInput); }, DispatcherPriority.Input);
        TasksPopup.Closed -= TasksPopup_Closed;
        TasksPopup.Closed += TasksPopup_Closed;
    }

    private void TasksPopup_Closed(object? sender, EventArgs e) => _tasksClosedAt = DateTime.UtcNow;

    private void TaskInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            TasksPopup.IsOpen = false;
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter || string.IsNullOrWhiteSpace(TaskInput.Text)) return;
        if (TaskLinkCheck.IsChecked == true && _taskTarget is { } t) _vm.AddTask(TaskInput.Text, t.Path, t.Line);
        else _vm.AddTask(TaskInput.Text);
        TaskInput.Clear();
        TaskLinkCheck.IsChecked = false;
        e.Handled = true;
    }

    private void DeleteTask_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ManualTask t) _vm.RemoveTask(t);
    }

    private void ClearDoneTasks_Click(object sender, RoutedEventArgs e) => _vm.ClearDoneTasks();

    private void TaskLocation_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ManualTask { File: { } rel } t) return;
        var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(_vm.Root, rel));
        if (!System.IO.File.Exists(full))
        {
            Views.BooDialog.Info(this, Loc.T("That file is gone"), Loc.F("{0} has been deleted or moved since the task was noted.", rel), tone: Views.DialogTone.Warning);
            return;
        }
        TasksPopup.IsOpen = false;
        OpenFileAt(full, t.Line ?? 1);
    }

    /// <summary>«See in the chat»: the conversation where the AI ticked off the task, with your message from then in view.</summary>
    private void TaskOrigin_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ManualTask t) return;
        TasksPopup.IsOpen = false;
        if (_vm.GoToTaskOrigin(t) is not { } message)
        {
            if (_vm.IsBusy) Views.BooDialog.Info(this, Loc.T("Not right now"), Loc.T("The AI is working: when it finishes you can go to that conversation."));
            else Views.BooDialog.Info(this, Loc.T("That conversation is gone"), Loc.T("It was deleted from the history."), tone: Views.DialogTone.Warning);
            return;
        }
        Dispatcher.BeginInvoke(() =>
        {
            if (ChatList.ItemContainerGenerator.ContainerFromItem(message) is FrameworkElement el)
            {
                el.BringIntoView();
                Controls.Motion.Enter(el, 6, 300); // a small movement so it's clear which one it is
            }
        }, DispatcherPriority.Loaded);
    }

    private void CodeTodo_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TodoHit hit) return;
        TasksPopup.IsOpen = false;
        OpenFileAt(hit.FullPath, hit.Line);
    }

    /// <summary>Right click in the editor → «Add task on this line…» (the line clicked, not the cursor's).</summary>
    private void AddTaskToEditorMenu()
    {
        if (Editor.ContextMenu is not System.Windows.Controls.ContextMenu menu) return;
        var item = new System.Windows.Controls.MenuItem { Header = Loc.T("Add task on this line…") };
        item.Click += (_, _) => OpenTasks(linkHere: true, line: _editorMenuLine);
        menu.Items.Add(new System.Windows.Controls.Separator());
        menu.Items.Add(item);
        Editor.ContextMenuOpening += (_, _) =>
        {
            var pos = Editor.GetPositionFromPoint(Mouse.GetPosition(Editor));
            _editorMenuLine = pos?.Line;
            item.IsEnabled = _vm.ActiveDocument is { IsDiff: false };
        };
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        // In the second editor, Ctrl+S and Ctrl+W are its own.
        // Debugging: F9 (breakpoint) and, while debugging, F5 / F10 / F11 / Shift+F11 / Shift+F5
        if (HandleDebugKeys(e)) { e.Handled = true; return; }
        // Ctrl+S with «Format on save» (in any editor)
        if (FormatOnSaveApplies(e)) { e.Handled = true; _ = FormatThenSaveAsync(); return; }
        if (HandleSplitKeys(e)) { e.Handled = true; return; }
        // Pasting into a terminal: BooSight does it, in the copied order (the control pasted it backwards).
        if (HandleTerminalPaste(e)) { e.Handled = true; return; }
        // Tab in a terminal: we give it to the terminal (autocomplete); WPF kept it to jump to the next control.
        if (HandleTerminalTab(e)) { e.Handled = true; return; }
        // First the palette (Ctrl+K) and your own shortcuts, which win over BooSight's.
        if (HandleHabitKeys(e)) { e.Handled = true; return; }
        // Ctrl+Alt+M: focus mode.
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt) && (e.Key == Key.System ? e.SystemKey : e.Key) == Key.M)
        {
            _vm.ToggleFocus();
            e.Handled = true;
            return;
        }
        // Ctrl+Alt+↓: the list of open files, like in Visual Studio. (With Alt held, the key arrives in SystemKey.)
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Down && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt) && _vm.Documents.Count > 0)
        {
            FileSearchPopup.IsOpen = true;
            e.Handled = true;
            return;
        }
        // Ctrl+Ñ (Ctrl+` on an English keyboard, it's the same key): open or collapse the terminal.
        if (key == Key.Oem3 && Keyboard.Modifiers == ModifierKeys.Control)
        {
            ToggleTerminal();
            e.Handled = true;
            return;
        }
        // Menu bar shortcuts.
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && key is Key.O or Key.S)
        {
            if (key == Key.O) MenuOpenProject_Click(this, e); else _vm.SaveAll();
            e.Handled = true;
            return;
        }
        // Esc with the tools on top of a file: go back to it.
        if (key == Key.Escape && _toolsOpen && Keyboard.Modifiers == ModifierKeys.None)
        {
            HideTools();
            e.Handled = true;
            return;
        }
        // Ctrl+Shift+T: the tasks panel.
        if (key == Key.T && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            OpenTasks();
            e.Handled = true;
            return;
        }
        if (HandleTabSwitch(e)) return; // Ctrl+Tab
        if (key == Key.W && Keyboard.Modifiers == ModifierKeys.Control && !InTerminal()) // in the terminal, Ctrl+W is its own
        {
            MenuCloseTab_Click(this, e);
            e.Handled = true;
            return;
        }
        // Ctrl+Shift+V with a .md open: preview ↔ text.
        if (key == Key.V && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && IsMarkdown(_vm.ActiveDocument) && !_toolsOpen && !_browserOpen)
        {
            ToggleMdPreview();
            e.Handled = true;
            return;
        }
        // Ctrl+P: search for a file in the project.
        if (key == Key.P && Keyboard.Modifiers == ModifierKeys.Control)
        {
            TreeSearchBox.Focus();
            TreeSearchBox.SelectAll();
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    // ───────────── Menu bar: File, Edit, View, Help ─────────────

    // ───────────── Project tools (button at the editor's top left) ─────────────

    // They show in the editor's spot: whenever no files are open and, if there are, when clicking the button (which toggles).
    private bool _toolsOpen;

    private void OpenTools_Click(object sender, RoutedEventArgs e)
    {
        if (_browserOpen) { _browserOpen = false; _toolsOpen = _vm.ActiveDocument is not null; UpdateToolsVisibility(); return; }
        if (_vm.ActiveDocument is null) return; // already being shown
        _toolsOpen = !_toolsOpen;
        UpdateToolsVisibility();
    }

    // ───────────── Browser (🌐 button, Tools card, View → Browser) ─────────────

    private bool _browserOpen;

    private void BrowserButton_Click(object sender, RoutedEventArgs e)
    {
        if (_browserOpen) HideBrowser();
        else OpenBrowser();
    }

    /// <summary>
    /// The AI started a server: the browser opens with the website (without asking). If you were already looking at a page,
    /// it isn't switched: the notice stays in the home panel.
    /// </summary>
    private void OnServersStarted(IReadOnlyList<string> urls)
    {
        if (!_vm.Settings.Current.BrowserAutoOpen) return;
        if (_browserOpen && BrowserPanel.HasPage && BrowserPanel.PanelHidden) return;
        // If you're typing (in the editor or the chat), your view and focus aren't changed: the browser waits.
        if (Editor.TextArea.IsKeyboardFocusWithin || ChatInput.IsKeyboardFocusWithin) return;
        BrowserPanel.QuietOpen = true; // opened by itself: without taking the keyboard to the address bar
        OpenBrowser();
        _ = BrowserPanel.OpenStartedAsync();
    }

    /// <summary>Shows the browser in the editor area (and opens that address, if given).</summary>
    public void OpenBrowser(string? url = null)
    {
        _browserOpen = true;
        _toolsOpen = false;
        UpdateToolsVisibility();
        if (url is not null) BrowserPanel.Navigate(url);
    }

    public void HideBrowser()
    {
        if (!_browserOpen) return;
        _browserOpen = false;
        UpdateToolsVisibility();
        if (_vm.ActiveDocument is { IsDiff: false }) Editor.Focus();
    }

    /// <summary>Goes back to the open file (if any).</summary>
    public void HideTools()
    {
        if (!_toolsOpen) return;
        _toolsOpen = false;
        UpdateToolsVisibility();
        if (_vm.ActiveDocument is { IsDiff: false }) Editor.Focus();
    }

    private void UpdateToolsVisibility()
    {
        bool browser = _browserOpen;
        bool show = !browser && (_toolsOpen || _vm.ActiveDocument is null);
        ToolsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        // Checked only when it covers a file (with no files, the spot already shows the tools)
        ToolsButton.Tag = _toolsOpen && _vm.ActiveDocument is not null ? "on" : null;

        bool wasShown = BrowserPanel.Visibility == Visibility.Visible;
        BrowserPanel.Visibility = browser ? Visibility.Visible : Visibility.Collapsed;
        BrowserButton.Tag = browser ? "on" : null;
        if (browser && !wasShown) _ = BrowserPanel.ShownAsync();
        else if (!browser && wasShown) BrowserPanel.Hidden();
    }

    // Clicking a tab (also the already active one) goes back to the file.
    private void Tabs_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // A tab's ✕ closes that tab, without taking you out of what you were looking at (browser, Tools).
        for (var d = e.OriginalSource as DependencyObject; d is not null && d != TabList; d = VisualTreeHelper.GetParent(d))
            if (d is System.Windows.Controls.Primitives.ButtonBase) return;
        HideTools();
        HideBrowser();
        Dispatcher.BeginInvoke(() => { if (_vm.ActiveDocument is { IsDiff: false }) Editor.Focus(); }, DispatcherPriority.Input);
    }

    /// <summary>An «AI» tool from the Tools screen: sent right away, in a new conversation.</summary>
    public void RunTool(string title, string prompt, bool readOnly)
    {
        Activate();
        _ = _vm.RunToolAsync(title, prompt, readOnly);
    }

    /// <summary>
    /// A path was clicked in the chat or in a Tools report. If it's this window's: it's searched in the project
    /// (as is, or the file whose path ending matches, if the AI gave it from another folder) and opened at that line.
    /// </summary>
    private bool OnMarkdownPath(Controls.MarkdownView view, string path, int? line)
    {
        if (Window.GetWindow(view) != this) return false;
        var rel = path.Trim().Trim('`', '"', '\'').Replace('/', System.IO.Path.DirectorySeparatorChar);
        if (rel.StartsWith("." + System.IO.Path.DirectorySeparatorChar)) rel = rel[2..];
        string? full = null;
        try
        {
            var direct = System.IO.Path.IsPathRooted(rel) ? rel : System.IO.Path.GetFullPath(System.IO.Path.Combine(_vm.Root, rel));
            if (System.IO.File.Exists(direct)) full = direct;
            else
            {
                var tail = System.IO.Path.DirectorySeparatorChar + rel.TrimStart(System.IO.Path.DirectorySeparatorChar);
                full = _vm.AllRoots.ToList().SelectMany(ProjectFiles.Enumerate).FirstOrDefault(p => p.EndsWith(tail, StringComparison.OrdinalIgnoreCase));
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.IO.IOException) { }
        if (full is null) return false;
        OpenFileAt(full, line ?? 1);
        return true;
    }

    /// <summary>Opens a file and puts the cursor on that line (centred on screen).</summary>
    public void OpenFileAt(string fullPath, int line)
    {
        // From the chat, tasks or the log: in passing (preview), so the bar doesn't fill up.
        _vm.OpenFilePreviewCommand.Execute(new FileNode(System.IO.Path.GetFileName(fullPath), fullPath, false));
        HideTools();
        Activate();
        Dispatcher.BeginInvoke(() =>
        {
            // A .md opened at a specific line: the text is needed to take the cursor there.
            if (line > 1 && _mdPreview && IsMarkdown(_vm.ActiveDocument)) { _mdPreview = false; UpdateMdPreview(); }
            if (Editor.Document is null || _vm.ActiveDocument is not { IsDiff: false }) return;
            // It couldn't be opened (binary, very large…): the one you had in front stays where it was.
            if (!string.Equals(_vm.ActiveDocument.FullPath, fullPath, StringComparison.OrdinalIgnoreCase)) return;
            line = Math.Clamp(line, 1, Editor.Document.LineCount);
            Editor.TextArea.Caret.Line = line;
            Editor.TextArea.Caret.Column = 1;
            Editor.ScrollTo(line, 1);
            Editor.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void MenuNewProject_Click(object sender, RoutedEventArgs e) => _vm.CreateProject(this);

    private void MenuOpenProject_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Loc.T("Open project: choose its folder"),
            InitialDirectory = System.IO.Path.GetDirectoryName(_vm.Root),
        };
        if (dialog.ShowDialog(this) == true) _vm.OpenProject(dialog.FolderName);
    }

    /// <summary>Projects ever opened in BooSight, newest to oldest (with their folder on the right).</summary>
    private void RecentProjectsMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != RecentProjectsMenu) return;
        RecentProjectsMenu.Items.Clear();
        var current = System.IO.Path.GetFullPath(_vm.Root).TrimEnd('\\');
        var recent = WorkspaceSessionStore.KnownRoots()
            .Select(r => System.IO.Path.GetFullPath(r).TrimEnd('\\'))
            .Where(r => !r.Equals(current, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .ToList();
        if (recent.Count == 0)
        {
            RecentProjectsMenu.Items.Add(new System.Windows.Controls.MenuItem { Header = Loc.T("(no other project yet)"), IsEnabled = false });
            return;
        }
        foreach (var root in recent)
        {
            var item = new System.Windows.Controls.MenuItem
            {
                Header = new System.IO.DirectoryInfo(root).Name,
                InputGestureText = ShortPath(System.IO.Path.GetDirectoryName(root) ?? ""),
                ToolTip = root,
            };
            item.Click += (_, _) => _vm.OpenProject(root);
            RecentProjectsMenu.Items.Add(item);
        }
    }

    /// <summary>«C:\Users\user\Documents\Projects» → «…\Documents\Projects» if long.</summary>
    private static string ShortPath(string path)
    {
        var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length <= 3 ? path : "…\\" + string.Join('\\', parts[^2..]);
    }

    private void MenuSaveAll_Click(object sender, RoutedEventArgs e) => _vm.SaveAll();

    private void MenuCloseTab_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.ActiveDocument is { } doc) _vm.CloseDocumentCommand.Execute(doc);
    }

    private void MenuShowHome_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current.MainWindow is MainWindow home) home.ShowHome();
    }

    private void MenuCloseProject_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>Exit BooSight: project windows close (each asks if something is unsaved) and then the main one.</summary>
    private void MenuExit_Click(object sender, RoutedEventArgs e)
    {
        foreach (var w in Application.Current.Windows.OfType<WorkspaceWindow>().Where(w => !w.Embedded).ToList())
        {
            w.Close();
            if (w.IsLoaded && w.IsVisible) return; // chose not to close (unsaved files, the AI working…)
        }
        Application.Current.MainWindow?.Close();
    }

    /// <summary>Undo, copy, paste…: on whatever had the cursor last (the editor or the chat box).</summary>
    private void MenuEdit_Click(object sender, RoutedEventArgs e)
    {
        var command = (sender as FrameworkElement)?.Tag switch
        {
            "Undo" => ApplicationCommands.Undo,
            "Redo" => ApplicationCommands.Redo,
            "Cut" => ApplicationCommands.Cut,
            "Copy" => ApplicationCommands.Copy,
            "Paste" => ApplicationCommands.Paste,
            "SelectAll" => ApplicationCommands.SelectAll,
            _ => null,
        };
        var target = FocusManager.GetFocusedElement(this) as IInputElement ?? Editor;
        if (command?.CanExecute(null, target) == true) command.Execute(null, target);
    }

    private void MenuFindFile_Click(object sender, RoutedEventArgs e)
    {
        TreeSearchBox.Focus();
        TreeSearchBox.SelectAll();
    }

    private void MenuToggleTerminal_Click(object sender, RoutedEventArgs e) => ToggleTerminal();

    /// <summary>Menu items that open the palette already filtered (Tag = what gets typed).</summary>
    private void MenuPalette_Click(object sender, RoutedEventArgs e) =>
        OpenPalette((sender as FrameworkElement)?.Tag as string ?? "");

    private void MenuTheme_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string theme) Themes.ThemeManager.Choose(theme);
    }

    private void MenuTasks_Click(object sender, RoutedEventArgs e) => OpenTasks();

    private void MenuShortcuts_Click(object sender, RoutedEventArgs e) => ShowShortcuts();
#if DEBUG
    internal void DevShortcuts() => ShowShortcuts();
#endif

    /// <summary>The keyboard shortcuts, by group and in two columns, with each key in its box.</summary>
    private void ShowShortcuts()
    {
        (string Group, (string Keys, string What)[] Rows)[] groups =
        [
            (Loc.T("Everything"), [("Ctrl+K", Loc.T("Command palette: approve, undo, view on your phone, the why of a line… (also F1 and Ctrl+Shift+P)"))]),
            (Loc.T("Search"),
            [
                ("Ctrl+F", Loc.T("In the open file (F3 next, Shift+F3 previous)")),
                (Loc.T("Ctrl+Shift+F"), Loc.T("In the whole project and the window's folders")),
                (Loc.T("F4 / Shift+F4"), Loc.T("Next or previous project result")),
            ]),
            (Loc.T("Files"),
            [
                ("Ctrl+P", Loc.T("Find a project file")),
                ("Ctrl+Alt+↓", Loc.T("Open files")),
                ("Ctrl+S", Loc.T("Save")),
                (Loc.T("Ctrl+Shift+S"), Loc.T("Save all")),
                ("Ctrl+W", Loc.T("Close tab")),
                (Loc.T("Ctrl+Shift+O"), Loc.T("Open another project")),
            ]),
            (Loc.T("Editor"),
            [
                (Loc.T("Ctrl+Space"), Loc.T("Autocomplete suggestions")),
                ("F12", Loc.T("Go to definition (also Ctrl+click)")),
                (Loc.T("Shift+F12"), Loc.T("Find where it's used")),
                ("Ctrl+Alt+← / →", Loc.T("Go back to where you were / forward")),
                ("F2", Loc.T("Rename across the project")),
                ("Ctrl+/", Loc.T("Comment or uncomment")),
                (Loc.T("Shift+Alt+F"), Loc.T("Format the file")),
                ("Ctrl+G", Loc.T("Go to line")),
                ("Alt+Z", Loc.T("Word wrap")),
                ("Ctrl++ / Ctrl+-", Loc.T("Bigger or smaller text")),
            ]),
            (Loc.T("Run and debug"),
            [
                ("F5", Loc.T("Run the last project again")),
                ("F6", Loc.T("Debug")),
                ("F9", Loc.T("Toggle a breakpoint")),
                ("F10 / F11", Loc.T("Step over or step into")),
            ]),
            (Loc.T("Terminal, tasks and problems"),
            [
                ("Ctrl+Ñ", Loc.T("Open or fold the terminal")),
                (Loc.T("Ctrl+Shift+T"), Loc.T("Your tasks and the code's TODOs")),
                (Loc.T("Ctrl+Shift+M"), Loc.T("Project errors and warnings")),
            ]),
            (Loc.T("Chat"),
            [
                ("Enter", Loc.T("Send (while the AI works, the message is queued)")),
                (Loc.T("Shift+Enter"), Loc.T("New line")),
                ("/", Loc.T("Commands")),
            ]),
        ];

        FrameworkElement Keys(string keys)
        {
            var row = new System.Windows.Controls.WrapPanel { VerticalAlignment = VerticalAlignment.Top };
            foreach (var part in keys.Split(" / "))
            {
                if (row.Children.Count > 0)
                {
                    var or = new System.Windows.Controls.TextBlock { Text = "/", Margin = new Thickness(4, 2, 4, 0), FontSize = 12 };
                    or.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFaint");
                    row.Children.Add(or);
                }
                var t = new System.Windows.Controls.TextBlock { Text = part, FontSize = 12 };
                t.SetResourceReference(System.Windows.Controls.TextBlock.FontFamilyProperty, "Mono");
                t.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "Text");
                var chip = new System.Windows.Controls.Border { Child = t, CornerRadius = new System.Windows.CornerRadius(6), Padding = new Thickness(6, 1, 6, 2), BorderThickness = new Thickness(1, 1, 1, 2), Margin = new Thickness(0, 0, 0, 3) };
                chip.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "Panel2");
                chip.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "LineStrong");
                row.Children.Add(chip);
            }
            return row;
        }

        var columns = new System.Windows.Controls.Grid();
        columns.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition());
        columns.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new System.Windows.GridLength(28) });
        columns.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition());
        var left = new System.Windows.Controls.StackPanel();
        var right = new System.Windows.Controls.StackPanel();
        System.Windows.Controls.Grid.SetColumn(right, 2);
        columns.Children.Add(left);
        columns.Children.Add(right);
        int total = groups.Sum(g => g.Rows.Length + 2), count = 0;
        foreach (var (group, rows) in groups)
        {
            var target = count < total / 2 ? left : right;
            count += rows.Length + 2;
            var h = new System.Windows.Controls.TextBlock { Text = group, FontSize = 14, FontWeight = FontWeights.Medium, Margin = new Thickness(0, target.Children.Count == 0 ? 0 : 16, 0, 6) };
            h.SetResourceReference(System.Windows.Controls.TextBlock.FontFamilyProperty, "Display");
            h.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "AccentText");
            target.Children.Add(h);
            foreach (var (keys, what) in rows)
            {
                var g = new System.Windows.Controls.Grid { Margin = new Thickness(0, 2, 0, 4) };
                g.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new System.Windows.GridLength(138) });
                g.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition());
                var w = new System.Windows.Controls.TextBlock { Text = what, TextWrapping = TextWrapping.Wrap, FontSize = 13 };
                w.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextDim");
                System.Windows.Controls.Grid.SetColumn(w, 1);
                g.Children.Add(Keys(keys));
                g.Children.Add(w);
                target.Children.Add(g);
            }
        }
        Views.BooDialog.Show(this, Views.DialogTone.Info, Loc.T("Keyboard shortcuts"), Loc.T("You can change them in Settings → Shortcuts (Ctrl+,)."),
            [new(Loc.T("Close"), 0, Views.DialogButtonKind.Primary)], Views.BooDialog.Well(columns, 480), width: 780);
    }

    // ───────────── Right click in the tree ─────────────

    private static FileNode? NodeOf(object sender) => (sender as FrameworkElement)?.DataContext as FileNode;

    /// <summary>A file: Explorer opens in its folder with the file selected. A folder: opens inside it.</summary>
    private void TreeRevealInExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is not { } node) return;
        try
        {
            if (node.IsDirectory && System.IO.Directory.Exists(node.FullPath))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{node.FullPath}\"") { UseShellExecute = true });
            else if (System.IO.File.Exists(node.FullPath))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{node.FullPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Services.Troubles.Report(Services.Doctor.Failed(Loc.T("Couldn't open File Explorer"), ex));
        }
    }

    /// <summary>Terminal in that folder (on a file, in the folder it's in).</summary>
    private void TreeOpenTerminal_Click(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is not { } node) return;
        ShowTerminal(node.IsDirectory ? node.FullPath : System.IO.Path.GetDirectoryName(node.FullPath)!);
    }

    // ───────────── Built-in terminal (thin tab under the editor, opens upwards) ─────────────

    /// <summary>
    /// The open terminals (the Windows Terminal engine inside BooSight), one tab each in the bottom bar.
    /// They all stay alive even if another is shown or the panel is collapsed.
    /// </summary>
    private readonly System.Collections.ObjectModel.ObservableCollection<TerminalSession> _terminals = [];
    private TerminalSession? _activeTerminal;

    /// <summary>
    /// The terminal's font size, in points. The terminal sized to the editor: 10 pt ≈ 13.3 px,
    /// between the editor's code (14 px) and the interface text (13 px). 11 pt looked big and 9 pt, small.
    /// </summary>
    private const int TerminalFontSize = 10;

    private bool IsTerminalOpen => TerminalPanel.Visibility == Visibility.Visible && !_bottomSearch;

    /// <summary>The «Terminal» tab: opens or collapses the panel (if there's no terminal, opens one).</summary>
    private void TerminalTab_Click(object sender, RoutedEventArgs e) => ToggleTerminal();

    /// <summary>The button under the files and the «+»: always a new terminal in the project folder.</summary>
    private void OpenTerminal_Click(object sender, RoutedEventArgs e) => NewTerminal(_vm.Root);

    private void TerminalNew_Click(object sender, RoutedEventArgs e) => NewTerminal(_vm.Root);

    private void ToggleTerminal()
    {
        if (IsTerminalOpen) HideTerminal();
        else if (_terminals.Count == 0) NewTerminal(_vm.Root);
        else ShowPanel();
    }

    /// <summary>Right click on a folder → «Open terminal here»: a new terminal in that folder.</summary>
    private void ShowTerminal(string dir) => NewTerminal(dir);

    private void ShowPanel()
    {
        ShowBottom(search: false);
        TerminalPanel.Visibility = Visibility.Visible;
        TerminalActions.Visibility = _activeTerminal is { IsReadOnly: true } ? Visibility.Collapsed : Visibility.Visible;
        TerminalTabsBar.Visibility = Visibility.Visible;
        TerminalTab.Tag = "open";
        TerminalNewsDot.Visibility = Visibility.Collapsed;
        if (_activeTerminal is { } active) active.HasNews = false;
        FocusCurrentSession();
    }

    /// <summary>Collapses the panel; whatever runs in the terminals keeps running.</summary>
    private void HideTerminal()
    {
        TerminalPanel.Visibility = Visibility.Collapsed;
        TerminalActions.Visibility = Visibility.Collapsed;
        TerminalTabsBar.Visibility = Visibility.Collapsed;
        TerminalTab.Tag = null;
        SearchTab.Tag = null;
        _bottomSearch = false;
        UpdateSearchTab();
        if (_vm.ActiveDocument is { IsDiff: false }) Editor.Focus();
    }

    /// <summary>A terminal in <paramref name="dir"/> with your shell (PowerShell, cmd, Git Bash, WSL). <paramref name="run"/>: a command on opening.</summary>
    private async void NewTerminal(string dir, string? run = null)
    {
        if (!System.IO.Directory.Exists(dir)) dir = _vm.Root;
        var chosen = _vm.Settings.Current.TerminalShell;
        var shell = Services.Habits.ShellFor(chosen);
        // You're never left without a terminal: if the chosen one isn't there or doesn't start, say why, offer the fix
        // and meanwhile open it with PowerShell.
        if (Services.Doctor.MissingShell(chosen, RunInFixTerminal) is { } missing) Services.Troubles.Report(missing);
        if (shell.Id == "wsl")
        {
            try
            {
                if (await Services.Doctor.CheckWslAsync(RunInFixTerminal) is { } wsl)
                {
                    Services.Troubles.Report(wsl);
                    shell = Services.Habits.ShellFor("powershell");
                }
            }
            catch (Exception ex) { Services.BooLog.Error("comprobar WSL", ex); }
        }
        OpenTerminal(dir, run, shell);
    }

    /// <summary>For fixes: a BooSight terminal with PowerShell running that command (everything that happens is visible).</summary>
    private void RunInFixTerminal(string command) =>
        Dispatcher.BeginInvoke(() => OpenTerminal(_vm.Root, command, Services.Habits.ShellFor("powershell")));

    private void OpenTerminal(string dir, string? run, Services.Habits.Shell shell)
    {
        var control = new EasyWindowsTerminalControl.EasyTerminalControl
        {
            StartupCommandLine = Services.Habits.CommandLine(shell, dir, run),
            FontFamilyWhenSettingTheme = new FontFamily(Loc.T("Cascadia Mono")),
            FontSizeWhenSettingTheme = TerminalFontSize,
            Theme = TerminalTheme(),
            Visibility = Visibility.Collapsed,
        };
#if DEBUG
        control.LogConPTYOutput = true; // to read what comes out in tests (DevHook «terminal-text»)
#endif

        // Tab name: the folder; if there's already one the same, with a number («OnlineShop 2»).
        var name = new System.IO.DirectoryInfo(dir).Name;
        if (string.IsNullOrEmpty(name)) name = dir;
        var title = name;
        for (int n = 2; _terminals.Any(t => string.Equals(t.Title, title, StringComparison.OrdinalIgnoreCase)); n++)
            title = $"{name} {n}";
        var session = new TerminalSession(title, dir, control);
        SharedTerminals.Register(session, this, _vm.ProjectName);

        _terminals.Add(session);
        TerminalHost.Children.Add(control);
        TerminalTabs.ItemsSource ??= _terminals;
        Activate(session);
        ShowPanel();
    }

    /// <summary>Shows that terminal and hides the others (they stay alive).</summary>
    private void Activate(TerminalSession session)
    {
        foreach (var t in _terminals)
        {
            t.IsActive = t == session;
            t.Control.Visibility = t == session ? Visibility.Visible : Visibility.Collapsed;
        }
        _activeTerminal = session;
        session.HasNews = false;
        // «Restart» is for normal terminals; the AI's one is only for looking.
        TerminalActions.Visibility = IsTerminalOpen && !session.IsReadOnly ? Visibility.Visible : Visibility.Collapsed;
        ShowShareState();
        if (IsTerminalOpen) FocusCurrentSession();
    }

    private void FocusCurrentSession()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsTerminalOpen || _activeTerminal is not { } current) return;
            RevealSession(current);
            current.Control.Focus();
        }, DispatcherPriority.Input);
    }

    private void RevealSession(TerminalSession session)
    {
        if (TerminalTabs.ItemContainerGenerator.ContainerFromItem(session) is FrameworkElement tab)
            tab.BringIntoView();
    }

    private void SessionStrip_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && IsTerminalOpen && _activeTerminal is { } current)
            RevealSession(current);
    }

    private void SessionStrip_Wheel(object sender, MouseWheelEventArgs e)
    {
        if (SessionStrip.ScrollableWidth <= 0 || Keyboard.Modifiers != ModifierKeys.None) return;
        SessionStrip.ScrollToHorizontalOffset(SessionStrip.HorizontalOffset - e.Delta);
        e.Handled = true;
    }

    // ───────────── The AI's terminal: its commands and their output, read-only ─────────────

    private TerminalSession? _agentTerminal;
    private bool _agentTurnStarted;

    /// <summary>
    /// The AI ran a command or its output arrived: it's recorded in its tab (created the first time and never closed).
    /// The panel doesn't open by itself: a dot shows on «Terminal» and on the tab until you look.
    /// </summary>
    private void OnAgentCommand(Ai.AgentEvent e, string agent)
    {
        var session = _agentTerminal ??= CreateAgentTerminal(agent);
        var log = (Controls.AgentLogView)session.Control;
        switch (e)
        {
            case Ai.CommandStartedEvent c:
                if (_agentTurnStarted)
                {
                    log.AddTurnHeader($"{DateTime.Now:HH:mm} · {agent}");
                    _agentTurnStarted = false;
                }
                log.AddCommand(c.Command, c.Description, c.Background);
                break;
            case Ai.CommandOutputEvent o:
                log.AddOutput(o.Output, o.IsError);
                break;
            default:
                return;
        }
        if (!(IsTerminalOpen && session.IsActive))
        {
            session.HasNews = true;
            if (!IsTerminalOpen) TerminalNewsDot.Visibility = Visibility.Visible;
        }
    }

    // ───────────── «Agents» tab: what each agent does, how they pass work around and what it costs ─────────────

    private TerminalSession? _agentsTab;

    /// <summary>Created on the AI's first turn (or when clicking the tokens in the «thinking…» strip) and never closed.</summary>
    private TerminalSession EnsureAgentsTab()
    {
        if (_agentsTab is not null) return _agentsTab;
        var view = new AgentsView(_vm.Agents) { Visibility = Visibility.Collapsed };
        var tab = _agentsTab = new TerminalSession(Loc.T("Agents"), Loc.T("What each agent does and what it uses (read-only)"), view, isReadOnly: true);
        int at = _agentTerminal is null ? 0 : _terminals.IndexOf(_agentTerminal) + 1;
        _terminals.Insert(at, tab);
        TerminalHost.Children.Add(view);
        TerminalTabs.ItemsSource ??= _terminals;
        if (_terminals.Count == 1) Activate(tab);
        // Dot on the tab when something happens and you aren't looking at it.
        _vm.Agents.Changed += () => { if (!(IsTerminalOpen && tab.IsActive)) tab.HasNews = true; };
        return tab;
    }

    /// <summary>«See details» in a turn's summary: the «Agents» tab (that turn's, if it's the last).</summary>
    private void TurnDetails_Click(object sender, RoutedEventArgs e) => OpenAgentsTab_Click(sender, e);

    private void OpenAgentsTab_Click(object sender, RoutedEventArgs e)
    {
        var tab = EnsureAgentsTab();
        Activate(tab);
        ShowPanel();
    }

    /// <summary>The AI's tab: a read-only view that looks like a terminal (goes first).</summary>
    private TerminalSession CreateAgentTerminal(string agent)
    {
        var log = new Controls.AgentLogView { Visibility = Visibility.Collapsed };
        log.AddNote(Loc.F("Here you see the commands {0} runs and what they return, as they arrive. Read-only.", agent));
        var session = new TerminalSession(agent, Loc.T("Commands the AI runs (read-only)"), log, isReadOnly: true);
        _terminals.Insert(0, session);
        TerminalHost.Children.Add(log);
        TerminalTabs.ItemsSource ??= _terminals;
        if (_terminals.Count == 1) Activate(session); // if it's the only one, it's the one shown when opening the panel
        return session;
    }

    private void TerminalSessionTab_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TerminalSession session) Activate(session);
    }

    /// <summary>Closes that terminal (and what it was running). If it was the last, the panel collapses.</summary>
    private async void TerminalSessionClose_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true; // so it doesn't reach the tab's click
        if ((sender as FrameworkElement)?.DataContext is not TerminalSession { ShowClose: true } session) return; // the AI's one isn't closed
        if (!await ConfirmTerminalActionAsync(session, restart: false)) return;
        int index = _terminals.IndexOf(session);
        if (index < 0) return;
        bool wasActive = session == _activeTerminal; // CloseTerminal sets it to null: check first
        CloseTerminal(session);
        if (_terminals.Count == 0) { HideTerminal(); return; }
        if (wasActive || _activeTerminal is null) Activate(_terminals[Math.Min(index, _terminals.Count - 1)]);
        else FocusCurrentSession();
    }

    private void CloseTerminal(TerminalSession session)
    {
        if (session.Control is EasyWindowsTerminalControl.EasyTerminalControl term)
        {
            try { term.ConPTYTerm?.StopExternalTermOnly(); } catch (Exception ex) { Services.BooLog.Error("stop the terminal", ex); }
        }
        SharedTerminals.Unregister(session); // the AI loses it at once
        TerminalHost.Children.Remove(session.Control);
        _terminals.Remove(session);
        if (_agentTerminal == session) _agentTerminal = null;
        if (_gitConsoleTab == session) _gitConsoleTab = null; // the git console (its history stays)
        if (_agentsTab == session) _agentsTab = null;
        if (_problemsTab == session) { _problemsTab = null; _problemsClosedByUser = true; } // it doesn't come back by itself until you ask for it
        if (_activeTerminal == session) _activeTerminal = null;
    }

    /// <summary>When the window closes: all the terminals, with what they were running.</summary>
    private void StopTerminal()
    {
        foreach (var p in _paneTerminals.Keys.ToList()) ReturnTerminal(p, show: false); // the ones next to the editors too
        foreach (var t in _terminals.ToList()) CloseTerminal(t);
    }

    /// <summary>BooSight's theme colours: editor background and font, and a 16-colour palette for a dark or light background.</summary>
    private Microsoft.Terminal.Wpf.TerminalTheme TerminalTheme()
    {
        Color C(string key, Color fallback) => TryFindResource(key) switch
        {
            SolidColorBrush b => b.Color,
            Color c => c,
            _ => fallback,
        };
        bool light = TryFindResource("ThemeIsLight") is true;
        uint V(Color c) => EasyWindowsTerminalControl.EasyTerminalControl.ColorToVal(c);
        uint H(uint rgb) => V(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        uint[] dark = [0x0C0C0C, 0xE74856, 0x16C60C, 0xC19C00, 0x3B78FF, 0xB4009E, 0x3A96DD, 0xCCCCCC,
                       0x767676, 0xFF6B6B, 0x4FE3A1, 0xF2D541, 0x8DB8FF, 0xD670D6, 0x61D6D6, 0xF2F2F2];
        uint[] lite = [0x383A42, 0xC9363F, 0x2E8B3E, 0x986801, 0x0A69C7, 0xA626A4, 0x0997B3, 0x7A7A7A,
                       0x4F525D, 0xE45649, 0x3D9A4D, 0xB07F00, 0x1F6FEB, 0xC577DD, 0x0E8FA6, 0x2A2C33];
        return new Microsoft.Terminal.Wpf.TerminalTheme
        {
            DefaultBackground = V(C("CodeBg", Color.FromRgb(0x12, 0x14, 0x18))),
            DefaultForeground = V(C("CodeInk", Color.FromRgb(0xE6, 0xE6, 0xE6))),
            DefaultSelectionBackground = V(C("EditorSelectionColor", Color.FromRgb(0x44, 0x4C, 0x5C))),
            CursorStyle = Microsoft.Terminal.Wpf.CursorStyle.BlinkingBar,
            ColorTable = (light ? lite : dark).Select(H).ToArray(),
        };
    }

    private async Task<bool> ConfirmTerminalActionAsync(TerminalSession session, bool restart)
    {
        if (session.Control is not EasyWindowsTerminalControl.EasyTerminalControl) return true;
        // The process query runs off the UI thread.
        bool running = _running.Values.Any(r => r.Session == session) ||
            (ShellPid(session) is int pid && await Task.Run(() => ChildPids(pid).Count > 0));
        if (!IsVisible || !_terminals.Contains(session) || (restart && session != _activeTerminal)) return false;
        if (!restart && !running) return true;
        return Views.BooDialog.Confirm(this,
            restart ? Loc.F("Restart “{0}”?", session.Title) : Loc.F("Close “{0}”?", session.Title),
            restart ? Loc.T("Running processes will stop and a new session will open in this terminal.")
                    : Loc.T("Closing this terminal will stop the process running in it."),
            restart ? Loc.T("Restart") : Loc.T("Stop and close"), danger: true);
    }

    /// <summary>Restarts the visible terminal (stops what it had running and reopens PowerShell).</summary>
    private async void TerminalRestart_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTerminal is not { Control: EasyWindowsTerminalControl.EasyTerminalControl term } session) return;
        if (!await ConfirmTerminalActionAsync(session, restart: true) || session != _activeTerminal) return;
        TerminalActions.IsEnabled = false;
        // A new session is a new decision: it stops being shared with the AI.
        if (session.IsShared) { SharedTerminals.SetShare(session, TerminalShare.None); ShowShareState(); }
        try
        {
            await term.RestartTerm();
            if (IsTerminalOpen && _activeTerminal == session) term.Focus();
        }
        catch (Exception ex)
        {
            Services.BooLog.Error("restart terminal", ex);
            if (IsVisible && _terminals.Contains(session))
                Views.BooDialog.Info(this, Loc.T("Couldn't restart"), Services.Doctor.Why(ex), tone: Views.DialogTone.Error);
        }
        finally { TerminalActions.IsEnabled = true; }
    }

    /// <summary>Change the height by dragging the panel's top edge (between 120 px and three quarters of the editor).</summary>
    private void TerminalResize_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        var max = Math.Max(160, (TerminalPanel.Parent as FrameworkElement)?.ActualHeight * 0.75 ?? 600);
        TerminalPanel.Height = Math.Clamp(TerminalPanel.Height - e.VerticalChange, 120, max);
    }

    private void TreeEditTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is { TemplateExt: { } ext } node) _vm.EditTemplate(ext, System.IO.Path.GetDirectoryName(node.FullPath)!);
    }

    /// <summary>The folder of the new-file templates (with a README on how they work).</summary>
    private void OpenTemplatesFolder()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Services.FileTemplates.UserDir);
            Services.FileTemplates.WriteReadme();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{Services.FileTemplates.UserDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
        {
            Services.Troubles.Report(Services.Doctor.Failed(Loc.T("Couldn't open File Explorer"), ex));
        }
    }

    private void TreeCopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is { } node) TryCopy(node.FullPath);
    }

    /// <summary>
    /// In a workspace, adds another project. In a normal project it doesn't change it: warns that a new workspace will be created
    /// with both (this one stays the same on its own) and opens the window to create it, already with both in the list.
    /// </summary>
    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = _vm.IsSpace ? Loc.F("Add project to {0}", _vm.ProjectName) : Loc.F("Join {0} with another project", _vm.ProjectName),
            InitialDirectory = _vm.IsSpace ? System.IO.Path.GetDirectoryName(_vm.ExtraFolders.FirstOrDefault() ?? _vm.Root) : System.IO.Path.GetDirectoryName(_vm.Root),
            Multiselect = _vm.IsSpace,
        };
        if (dialog.ShowDialog(this) != true) return;
        if (_vm.IsSpace)
        {
            foreach (var f in dialog.FolderNames)
                if (_vm.AddFolder(f) is { } why) Views.BooDialog.Info(this, Loc.T("The folder wasn't added"), why, tone: Views.DialogTone.Warning);
            return;
        }
        JoinWith(dialog.FolderName);
    }

    /// <summary>Normal project + another: warns that a new workspace is created with both and opens the window to create it.</summary>
    private void JoinWith(string folder)
    {
        var other = System.IO.Path.GetFileName(folder.TrimEnd('\\'));
        NewSpace([_vm.Root, folder],
            Loc.F("{0} is a normal project. To work with {1} and {2} together, a new space will be created: ", _vm.ProjectName, _vm.ProjectName, other) +
            Loc.F("another BooSight project that contains both. {0} stays the same on its own (its chat and history don't change).", _vm.ProjectName));
    }

    private void MenuNewSpace_Click(object sender, RoutedEventArgs e) => NewSpace(_vm.IsSpace ? [] : [_vm.Root], null);

    private void NewSpace(IEnumerable<string> folders, string? intro)
    {
        var window = new Views.NewSpaceWindow(_vm.Settings, folders, intro) { Owner = this };
        if (window.ShowDialog() == true && window.CreatedFolder is { } created) _vm.OpenProject(created);
    }

    private void RemoveFolder_Click(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is { IsExtraRoot: true } node) _vm.RemoveFolder(node.FullPath);
    }

    private void TreeCopyRelativePath_Click(object sender, RoutedEventArgs e)
    {
        if (NodeOf(sender) is { } node) TryCopy(System.IO.Path.GetRelativePath(_vm.Root, node.FullPath));
    }

    private static void TryCopy(string text)
    {
        try { Clipboard.SetText(text); } catch (System.Runtime.InteropServices.COMException) { /* portapapeles ocupado */ }
    }

    // ───────────── Search files in the project (box above the tree) ─────────────

    private int _treeSearchTicket;

    /// <summary>The files found, in the order they appear in the tree (to move with ↑ ↓).</summary>
    private List<FileNode> _searchFiles = [];
    private int _searchIndex = -1;

    /// <summary>
    /// When typing, the tree itself switches to showing the results: each file inside its (expanded) folder.
    /// When cleared, the project tree comes back as it was.
    /// </summary>
    private async void TreeSearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        var q = TreeSearchBox.Text.Trim();
        int ticket = ++_treeSearchTicket;
        if (q.Length == 0)
        {
            FileTree.ItemsSource = _vm.Tree;
            TreeSearchEmpty.Visibility = Visibility.Collapsed;
            FileTree.Visibility = Visibility.Visible;
            _searchFiles = [];
            return;
        }

        var (roots, count) = await _vm.SearchTreeAsync(q);
        if (ticket != _treeSearchTicket) return; // something else has been typed already
        FileTree.ItemsSource = roots;
        FileTree.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TreeSearchEmpty.Visibility = count > 0 ? Visibility.Collapsed : Visibility.Visible;

        _searchFiles = [];
        void Collect(IEnumerable<FileNode> nodes)
        {
            foreach (var n in nodes)
                if (n.IsDirectory) Collect(n.Children); else _searchFiles.Add(n);
        }
        Collect(roots);
        SelectSearchFile(_searchFiles.Count > 0 ? 0 : -1);
    }

    private void SelectSearchFile(int index)
    {
        if (_searchIndex >= 0 && _searchIndex < _searchFiles.Count) _searchFiles[_searchIndex].IsSelected = false;
        _searchIndex = index;
        if (index >= 0 && index < _searchFiles.Count) _searchFiles[index].IsSelected = true;
    }

    private void TreeSearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        int count = _searchFiles.Count;
        switch (e.Key)
        {
            case Key.Down when count > 0:
                SelectSearchFile(Math.Min(count - 1, _searchIndex + 1));
                break;
            case Key.Up when count > 0:
                SelectSearchFile(Math.Max(0, _searchIndex - 1));
                break;
            case Key.Enter when _searchIndex >= 0 && _searchIndex < count:
                // The search stays typed: that way several can be opened in a row.
                _vm.OpenFileCommand.Execute(_searchFiles[_searchIndex]);
                Editor.Focus();
                break;
            case Key.Escape:
                TreeSearchBox.Clear();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void TreeSearchClear_Click(object sender, RoutedEventArgs e)
    {
        TreeSearchBox.Clear();
        TreeSearchBox.Focus();
    }

    private void FileSearchPopup_Opened(object? sender, EventArgs e)
    {
        FileSearchBox.Text = "";
        FilterOpenFiles();
        Dispatcher.BeginInvoke(() => { FileSearchBox.Focus(); Keyboard.Focus(FileSearchBox); }, DispatcherPriority.Input);
    }

    private void FileSearchPopup_Closed(object? sender, EventArgs e) => _fileSearchClosedAt = DateTime.UtcNow;

    private void FileSearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => FilterOpenFiles();

    /// <summary>The open ones whose name or path contains what was typed; those starting with it first, and the active one on top if nothing is typed.</summary>
    private void FilterOpenFiles()
    {
        var q = FileSearchBox.Text.Trim();
        var matches = _vm.Documents
            .Where(d => q.Length == 0 || d.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || d.RelPath.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => q.Length > 0 && d.Title.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(d => q.Length > 0 && d.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(d => d.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
        FileSearchList.ItemsSource = matches;
        FileSearchList.SelectedItem = q.Length == 0 && matches.Contains(_vm.ActiveDocument!) ? _vm.ActiveDocument : matches.FirstOrDefault();
        if (FileSearchList.SelectedItem is not null) FileSearchList.ScrollIntoView(FileSearchList.SelectedItem);
        FileSearchEmpty.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FileSearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        int count = FileSearchList.Items.Count;
        switch (e.Key)
        {
            case Key.Down when count > 0:
                FileSearchList.SelectedIndex = (FileSearchList.SelectedIndex + 1) % count;
                break;
            case Key.Up when count > 0:
                FileSearchList.SelectedIndex = (FileSearchList.SelectedIndex - 1 + count) % count;
                break;
            case Key.Enter:
                OpenSearchedFile();
                break;
            case Key.Escape:
                FileSearchPopup.IsOpen = false;
                break;
            default:
                return;
        }
        if (FileSearchList.SelectedItem is not null) FileSearchList.ScrollIntoView(FileSearchList.SelectedItem);
        e.Handled = true;
    }

    private void FileSearchList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => OpenSearchedFile();

    private void OpenSearchedFile()
    {
        if (FileSearchList.SelectedItem is not EditorDocument doc) return;
        FileSearchPopup.IsOpen = false;
        _vm.ActiveDocument = doc;
        if (!doc.IsDiff) Editor.Focus();
    }

    // The popup closes by itself when clicking outside; if that click was on the button itself, it mustn't reopen.
    private DateTime _historyClosedAt;

    private void HistoryPopup_Closed(object? sender, EventArgs e) => _historyClosedAt = DateTime.UtcNow;

    private void HistoryButton_Click(object sender, RoutedEventArgs e)
    {
        if ((DateTime.UtcNow - _historyClosedAt).TotalMilliseconds < 250) return;
        _vm.IsHistoryOpen = !_vm.IsHistoryOpen;
    }

    // Same trick as the history: the click that closes the popup mustn't reopen it.
    private DateTime _backgroundClosedAt;

    private void BackgroundPopup_Closed(object? sender, EventArgs e) => _backgroundClosedAt = DateTime.UtcNow;

    private void BackgroundButton_Click(object sender, RoutedEventArgs e)
    {
        if ((DateTime.UtcNow - _backgroundClosedAt).TotalMilliseconds < 250) return;
        BackgroundPopup.IsOpen = !BackgroundPopup.IsOpen;
        if (BackgroundPopup.IsOpen) _ = _vm.RefreshBackgroundAsync(); // what's inside may have changed (a server that went down…)
    }

    private void StopBackground_Click(object sender, RoutedEventArgs e)
    {
        BackgroundPopup.IsOpen = false;
        _vm.StopBackgroundCommand.Execute(null);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        var runs = _running.Values.Where(r => TerminalAlive(r.Session)).Select(r => r.Target.Name).ToList();
        var warning = _vm.IsBusy
            ? Loc.T("If you close now, it stops halfway. What it already changed stays as it is.")
            : "";
        if (runs.Count > 0)
            warning += (warning.Length > 0 ? "\n\n" : "") + Loc.F("The following will stop running: {0}.", string.Join(", ", runs));
        if (warning.Length > 0 &&
            !Views.BooDialog.Confirm(this, _vm.IsBusy ? Loc.T("The AI is working") : Loc.T("Close the workspace?"),
                warning, Loc.T("Stop and close"), Loc.T("Keep working"), danger: true))
        {
            e.Cancel = true;
            return;
        }

        if (_vm.HasUnsavedChanges)
        {
            var unsaved = _vm.Documents.Where(d => d.IsDirty).Select(d => d.FileName).ToList();
            var r = Views.BooDialog.AskSave(this, Loc.T("Save before closing?"), Loc.T("These files have unsaved changes. If you don't save them, they're lost."),
                Views.BooDialog.Well(Views.BooDialog.Bullets(unsaved, mark: "●", markBrush: "AccentText")));
            if (r == Views.SaveAnswer.Cancel) { e.Cancel = true; return; }
            if (r == Views.SaveAnswer.Save)
                foreach (var d in _vm.Documents.Where(d => d.IsDirty).ToList())
                    if (!_vm.TrySave(d)) { e.Cancel = true; return; } // one couldn't be saved: the window stays open
        }
        // Only now (it can no longer be cancelled), and only if the AI is working: what it left running in earlier turns keeps going.
        if (_vm.IsBusy) _vm.StopCommand.Execute(null);
        _vm.SaveSession();
        base.OnClosing(e);
    }
}
