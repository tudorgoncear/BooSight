using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Boo.Controls;
using Boo.Models;
using Boo.ViewModels;

namespace Boo;

public partial class MainWindow : Window
{
    private static readonly IEasingFunction EaseOut = new QuinticEase { EasingMode = EasingMode.EaseOut };

    /// <summary>
    /// The explanation in two columns if there's room (what you read on the left; files and questions on the right);
    /// on narrow screens, one below the other.
    /// </summary>
    private void DetailScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wide = e.NewSize.Width >= 1250;
        DetailHeading.FontSize = e.NewSize.Width < 500 ? 24 : 29;
        DetailHeading.LineHeight = e.NewSize.Width < 500 ? 30 : 37;
        Grid.SetColumn(DetailSide, wide ? 2 : 0);
        Grid.SetRow(DetailSide, wide ? 0 : 1);
        DetailGap.Width = new GridLength(wide ? 40 : 0);
        DetailSideCol.Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        DetailSide.Margin = new Thickness(0, wide ? 6 : 0, 0, 0);
    }

    private readonly DispatcherTimer _bubbleTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _calmTimer = new() { Interval = TimeSpan.FromSeconds(1.8) };
    private MainViewModel? _vm;
    private Explanation? _bubbleItem;

    public MainWindow()
    {
        InitializeComponent();
        _bubbleTimer.Tick += (_, _) => HideBubble();
        _calmTimer.Tick += (_, _) => { _calmTimer.Stop(); UpdateGhost(); };
        DataContextChanged += (_, _) => Attach(DataContext as MainViewModel);
        Services.Updater.Progress += OnUpdateProgress;
        Closed += (_, _) => Services.Updater.Progress -= OnUpdateProgress;
        ContentRendered += (_, _) =>
        {
            ShowAccount();
            Services.Accounts.Changed += () => Dispatcher.InvokeAsync(ShowAccount);
        };
    }

    // ───── Account and models, also with no project open ─────

    /// <summary>Bottom left: your email with its initial if you're signed in, «Sign in» if not. With no accounts in BooSight, it doesn't show.</summary>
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
    private void Feedback_Click(object sender, RoutedEventArgs e) => Views.FeedbackDialog.Open(this);

    /// <summary>The server box: collapsed to one line; when clicked, the notification options.</summary>
    private void StatusHeader_Click(object sender, RoutedEventArgs e)
    {
        bool open = StatusDetails.Visibility != Visibility.Visible;
        StatusDetails.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        StatusChevronTurn.Angle = open ? 180 : 0;
    }

    /// <summary>The chat without a project, on the right side of this window (instead of Home).</summary>
    private void Chat_Click(object sender, RoutedEventArgs e) => OpenChat();

    private Workspace.WorkspaceWindow? _chat;

    internal void OpenChat()
    {
        if (DataContext is not ViewModels.MainViewModel vm) return;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!IsVisible) Show();
        Activate();
        vm.ShowChatCommand.Execute(null); // → OnVmChanged places and shows it
    }

    /// <summary>
    /// The chat is the usual chat window (with everything it has), borderless and glued on top of the «ChatHost» gap: it
    /// moves and resizes with this window, and hides when going to Home or Explanations (the conversation is still there).
    /// </summary>
    private void ShowEmbeddedChat(bool show)
    {
        if (!show) { _chat?.Hide(); return; }
        if (_vm is not { } vm) return;
        if (_chat is null)
        {
            System.IO.Directory.CreateDirectory(Workspace.WorkspaceViewModel.ChatRoot);
            _chat = new Workspace.WorkspaceWindow(new Workspace.WorkspaceViewModel(Workspace.WorkspaceViewModel.ChatRoot, vm.Settings, vm.Store), embedded: true)
            {
                Owner = this,
            };
            _chat.Closed += (_, _) =>
            {
                _chat = null;
                if (_vm?.IsChat == true) _vm.ShowHomeCommand.Execute(null);
            };
        }
        // After placing the gap (which just appeared), the window on top.
        Dispatcher.BeginInvoke(() =>
        {
            if (_chat is null || _vm?.IsChat != true || !IsVisible) return;
            PlaceChat();
            if (!_chat.IsVisible) _chat.Show();
            _chat.Activate();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>Exactly over the chat gap, in screen coordinates.</summary>
    private void PlaceChat()
    {
        if (_chat is null || ChatHost.ActualWidth <= 0 || PresentationSource.FromVisual(this) is not { CompositionTarget: { } target }) return;
        var topLeft = target.TransformFromDevice.Transform(ChatHost.PointToScreen(new Point(0, 0)));
        _chat.Left = topLeft.X;
        _chat.Top = topLeft.Y;
        _chat.Width = ChatHost.ActualWidth;
        _chat.Height = ChatHost.ActualHeight;
    }

    /// <summary>
    /// The models store from Home. With no chat open, «Use» sets it as your AI for the next project you open.
    /// </summary>
    private void Models_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is not { } vm) return;
        new Views.ModelStoreWindow(_ => Task.CompletedTask, id =>
        {
            var s = vm.Settings.Current.Copy();
            s.FavoriteProvider = $"Ollama · {id}";
            vm.Settings.Save(s);
            Services.Troubles.Report(new Services.Trouble("modelo-elegido", Loc.F("{0} will be your AI when you open a project.", id)) { IsInfo = true });
        }) { Owner = this }.Show();
    }

    private void OnUpdateProgress(string? text, double percent) => Dispatcher.InvokeAsync(() =>
    {
        UpdateBox.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateText.Text = text ?? "";
        UpdateBar.Value = percent;
    });

    private void Attach(MainViewModel? vm)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmChanged;
            _vm.ExplanationArrived -= OnArrived;
        }
        _vm = vm;
        if (vm is null) return;
        vm.PropertyChanged += OnVmChanged;
        if (ChatHost.Tag is null)
        {
            ChatHost.Tag = true;
            ChatHost.SizeChanged += (_, _) => PlaceChat();
            LocationChanged += (_, _) => PlaceChat();
            StateChanged += (_, _) => Dispatcher.BeginInvoke(PlaceChat, System.Windows.Threading.DispatcherPriority.Loaded);
            // When this window hides (to the tray), the chat does too; when it comes back, so does the chat, if it was there.
            IsVisibleChanged += (_, _) => ShowEmbeddedChat(IsVisible && _vm?.IsChat == true);
        }
        vm.ExplanationArrived += OnArrived;
        UpdateGhost();
    }

    private void ClearExplanationSearch_Click(object sender, RoutedEventArgs e)
    {
        Search.Clear();
        Search.Focus();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Selected)) DetailScroll.ScrollToTop();
        if (e.PropertyName is nameof(MainViewModel.ServerRunning) or nameof(MainViewModel.ServerStatus)) UpdateGhost();
        if (e.PropertyName == nameof(MainViewModel.IsChat)) ShowEmbeddedChat(_vm?.IsChat == true);
    }

    /// <summary>The ghost listens if the server is running, sleeps if it stopped and waits while it starts.</summary>
    private void UpdateGhost()
    {
        if (_vm is null || _calmTimer.IsEnabled) return;
        HeaderGhost.Mood = _vm.ServerRunning ? GhostMood.Listening
            : _vm.ServerStatus != Loc.T("Starting server…") ? GhostMood.Sleeping
            : GhostMood.Idle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FLASHWINFO info);

    private void FlashTaskbar()
    {
        var info = new FLASHWINFO
        {
            cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
            hwnd = new WindowInteropHelper(this).Handle,
            dwFlags = 2 /* FLASHW_TRAY */, uCount = 1,
        };
        if (info.hwnd != IntPtr.Zero) FlashWindowEx(ref info);
    }

    // ───────────── An explanation arrives: hop, speech bubble and card entrance ─────────────

    private void OnArrived(Explanation e)
    {
        // No bubble or flash if you're in focus mode or if it's a type you almost never open: it just enters the list.
        if (!Services.Attention.ShouldHighlight(e))
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (List.ItemContainerGenerator.ContainerFromItem(e) is ListBoxItem quiet) Motion.Enter(quiet, -10, 240);
            }, DispatcherPriority.Loaded);
            return;
        }
        HeaderGhost.Mood = GhostMood.Excited;
        _calmTimer.Stop();
        _calmTimer.Start();

        _bubbleItem = e;
        BubbleHeading.Text = Loc.F("New explanation from {0}!", e.Agent);
        BubbleTitle.Text = e.Title;
        ShowBubble();

        // If BooSight is behind the IDE or minimised, the taskbar button signals it (a flash and it stays highlighted).
        if (!IsActive && e.Category == "seguridad") FlashTaskbar(); // the taskbar only for risks

        // The new card enters only once (not when scrolling or filtering).
        Dispatcher.BeginInvoke(() =>
        {
            if (List.ItemContainerGenerator.ContainerFromItem(e) is ListBoxItem item) Motion.Enter(item, -10, 240);
        }, DispatcherPriority.Loaded);
    }

    private void ShowBubble()
    {
        _bubbleTimer.Stop();
        bool wasHidden = Bubble.Visibility != Visibility.Visible;
        // The ghost "speaks" right below itself: the bubble takes the status card's spot
        // (which hides without moving anything) and its tail points at the ghost. It doesn't cover the list or the search.
        if (Content is UIElement root)
        {
            var top = StatusCard.TranslatePoint(new Point(0, 0), root);
            Bubble.Margin = new Thickness(top.X, top.Y - 10, 0, 0);
            Bubble.Width = StatusCard.ActualWidth;
        }
        StatusCard.Visibility = Visibility.Hidden;
        Bubble.Visibility = Visibility.Visible;
        if (wasHidden)
        {
            Bubble.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = EaseOut });
            if (!GhostView.ReduceMotion)
            {
                // It comes out of the ghost: grows from the tail, from 0.94 to 1, and drops 6 px.
                var grow = new DoubleAnimation(0.94, 1, TimeSpan.FromMilliseconds(240)) { EasingFunction = EaseOut };
                BubbleScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
                BubbleScale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
                BubbleMove.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-6, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = EaseOut });
            }
        }
        else Bubble.BeginAnimation(OpacityProperty, null);
        Bubble.Opacity = 1;
        if (!Bubble.IsMouseOver) _bubbleTimer.Start();
    }

    private void HideBubble()
    {
        _bubbleTimer.Stop();
        if (Bubble.Visibility != Visibility.Visible) return;
        // Leaving is faster than entering.
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(140));
        fade.Completed += (_, _) =>
        {
            if (Bubble.Opacity >= 0.01) return;
            Bubble.Visibility = Visibility.Collapsed;
            StatusCard.Visibility = Visibility.Visible;
        };
        Bubble.BeginAnimation(OpacityProperty, fade);
    }

    private void Bubble_Click(object sender, MouseButtonEventArgs e)
    {
        if (_vm is not null && _bubbleItem is not null)
        {
            _vm.ShowExplanation(_bubbleItem.Id);
            List.ScrollIntoView(_bubbleItem);
        }
        HideBubble();
    }

    // Like well-made notifications: with the mouse over it, it doesn't go away.
    private void Bubble_MouseEnter(object sender, MouseEventArgs e) => _bubbleTimer.Stop();
    private void Bubble_MouseLeave(object sender, MouseEventArgs e)
    {
        _bubbleTimer.Interval = TimeSpan.FromSeconds(2);
        _bubbleTimer.Start();
    }

    private static bool HasProjects => Application.Current.Windows.OfType<Workspace.WorkspaceWindow>()
        .Any(w => !w.Embedded && w.IsVisible);

    internal void ShowHome()
    {
        _vm?.ShowHomeCommand.Execute(null);
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    // When the last project closes, don't leave the app hidden or interrupt an active chat.
    internal void ProjectClosed()
    {
        if (IsVisible || Dispatcher.HasShutdownStarted) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (IsVisible || HasProjects || Application.Current?.MainWindow != this) return;
            if (_chat?.DataContext is Workspace.WorkspaceViewModel { IsBusy: true }) OpenChat();
            else Close();
        });
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (HasProjects)
        {
            e.Cancel = true;
            // WPF doesn't allow changing visibility while closing is being processed.
            Dispatcher.InvokeAsync(() =>
            {
                if (IsVisible && HasProjects) Hide();
            });
        }
        else if (_chat is { } chat)
        {
            chat.Close();
            if (_chat != null)
            {
                e.Cancel = true;
                Dispatcher.InvokeAsync(OpenChat);
            }
        }
        base.OnClosing(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers == ModifierKeys.Control;

        // Ctrl+K (or F1, Ctrl+Shift+P): the command palette.
        if (HandlePaletteKey(e)) { e.Handled = true; return; }

        // Ctrl+Alt+M: focus mode (nothing interrupts until turned off). With Alt, the key arrives in SystemKey.
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt) && (e.Key == Key.System ? e.SystemKey : e.Key) == Key.M)
        {
            _vm?.ToggleFocusCommand.Execute(null);
            e.Handled = true;
            return;
        }

        // Ctrl+, : Settings, like in most editors.
        if (ctrl && e.Key == Key.OemComma && _vm is not null)
        {
            _vm.OpenSettingsCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.F)
        {
            if (GlossaryHost.IsVisible) GlossaryHost.FocusSearch();
            else if (HomePage.IsVisible) HomePage.FocusSearch();
            else if (Search.IsVisible) { Search.Focus(); Search.SelectAll(); }
            else return;
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && HomePage.IsVisible && HomePage.ClearSearch()) e.Handled = true;
        else if (e.Key == Key.Escape && Search.IsKeyboardFocused && Search.Text.Length > 0)
        {
            Search.Clear();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && Bubble.Visibility == Visibility.Visible)
        {
            Bubble.BeginAnimation(OpacityProperty, null);
            Bubble.Visibility = Visibility.Collapsed; // via keyboard, no animation
            StatusCard.Visibility = Visibility.Visible;
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.Enter && QuestionBox.IsKeyboardFocused && _vm is not null)
        {
            if (_vm.AskQuestionCommand.CanExecute(null)) _vm.AskQuestionCommand.Execute(null);
            e.Handled = true;
        }

        base.OnPreviewKeyDown(e);
    }
}
