using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Boo.Services;

namespace Boo.Views;

/// <summary>
/// «Send a problem or an idea»: choose which it is, a sentence, the details and, if you want a reply, your email. With the
/// technical data that helps (version, Windows, language, AI and, for a problem, the end of the log without paths or emails).
/// The official build's extension sends it; without it (built from GitHub), the text is copied to paste it there.
/// </summary>
public static class FeedbackDialog
{
    public static void Open(Window? owner, string? kind = null)
    {
        bool idea = kind == "idea";

        // ── What it is: two cards, the chosen one with a yellow border ──
        Border? problemCard = null, ideaCard = null;
        TextBlock? hint = null;
        Border Card(string title, string sub, string icon, bool selected, Action pick)
        {
            var path = new Path
            {
                Data = Geometry.Parse(icon), Width = 18, Height = 18, Stretch = Stretch.Uniform, StrokeThickness = 2,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round, Margin = new Thickness(0, 1, 10, 0),
                VerticalAlignment = VerticalAlignment.Top,
            };
            path.SetResourceReference(Shape.StrokeProperty, "AccentText");
            var t = new TextBlock { Text = title, FontWeight = FontWeights.Bold, FontSize = 14 };
            t.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            var s = new TextBlock { Text = sub, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
            s.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
            var content = new DockPanel { Children = { path, new StackPanel { Children = { t, s } } } };
            DockPanel.SetDock(path, Dock.Left);
            var card = new Border
            {
                Child = content, CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 12, 14, 12), BorderThickness = new Thickness(1.5),
                Cursor = Cursors.Hand, Focusable = true, Tag = selected,
            };
            card.SetResourceReference(Border.BackgroundProperty, "Bg");
            card.SetResourceReference(Border.BorderBrushProperty, selected ? "Accent" : "Line");
            card.MouseLeftButtonUp += (_, _) => pick();
            card.KeyDown += (_, e) => { if (e.Key is Key.Space or Key.Enter) { pick(); e.Handled = true; } };
            return card;
        }
        var title = Box(Loc.T("Sum it up in one sentence"));
        var text = Box("", multiline: true, name: Loc.T("What happened, or what the idea is"));
        var email = Box(Loc.T("Your email, if you want a reply (optional)"));
        if (Accounts.Current is { SignedIn: true, Email: { } mail }) ((TextBox)email.Children[0]).Text = mail;

        void Pick(bool isIdea)
        {
            idea = isIdea;
            problemCard!.SetResourceReference(Border.BorderBrushProperty, isIdea ? "Line" : "Accent");
            ideaCard!.SetResourceReference(Border.BorderBrushProperty, isIdea ? "Accent" : "Line");
            hint!.Text = isIdea ? Loc.T("What would you like, and what would it help you with?") : Loc.T("What were you doing, what did you expect, and what happened?");
        }
        problemCard = Card(Loc.T("Something doesn't work"), Loc.T("An error, something odd, or something not doing what it should"),
            "M8,2 L9.88,3.88 M14.12,3.88 L16,2 M9,7.13 L9,6 A3,3 0 1 1 15,6 L15,7.13 M12,20 A6,6 0 0 1 6,14 L6,11 A4,4 0 0 1 10,7 L14,7 A4,4 0 0 1 18,11 L18,14 A6,6 0 0 1 12,20 Z M12,20 L12,11 M6.53,9 A4,4 0 0 1 3,5 M6,13 L2,13 M3,21 A4,4 0 0 1 6.8,17 M20.97,5 A4,4 0 0 1 17.47,9 M22,13 L18,13 M17.2,17 A4,4 0 0 1 21,21",
            !idea, () => Pick(false));
        ideaCard = Card(Loc.T("I have an idea"), Loc.T("Something you'd like BooSight to have"),
            "M15,14 C15.2,13 15.7,12.3 16.5,11.5 C17.5,10.6 18,9.3 18,8 A6,6 0 0 0 6,8 C6,9 6.2,10.2 7.5,11.5 C8.2,12.2 8.8,13 9,14 M9,18 L15,18 M10,22 L14,22",
            idea, () => Pick(true));
        var cards = new Grid();
        cards.ColumnDefinitions.Add(new ColumnDefinition());
        cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        cards.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(ideaCard, 2);
        cards.Children.Add(problemCard);
        cards.Children.Add(ideaCard);

        hint = (TextBlock)text.Children[1];
        Pick(idea);

        var technical = new CheckBox
        {
            Content = new TextBlock
            {
                Text = Loc.T("Add technical details (BooSight and Windows version, language, AI and, for a problem, the end of the log, without keys, paths, project names or emails)"),
                TextWrapping = TextWrapping.Wrap,
            },
            IsChecked = false, Margin = new Thickness(0, 12, 0, 0), FontSize = 12.5,
        };
        technical.SetResourceReference(Control.ForegroundProperty, "TextDim");
        var status = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
        status.SetResourceReference(TextBlock.ForegroundProperty, "Err");

        bool canSend = Feedback.CanSend;
        var form = BooDialog.Stack(cards, Label(Loc.T("Title")), title, Label(Loc.T("Tell us about it")), text,
            canSend ? Label(Loc.T("Email")) : null, canSend ? email : null, technical, status);
        var titleBox = (TextBox)title.Children[0];
        var textBox = (TextBox)text.Children[0];
        var emailBox = (TextBox)email.Children[0];
        // Typing starts in the title (not on «Send»: Enter immediately gave a missing-title warning).
        titleBox.Loaded += (_, _) => titleBox.Dispatcher.BeginInvoke(() => titleBox.Focus(), System.Windows.Threading.DispatcherPriority.ContextIdle);

        string Compose() => $"[{(idea ? "Idea" : "Problema")}] {titleBox.Text.Trim()}\n\n{textBox.Text.Trim()}"
            + (technical.IsChecked == true ? "\n\n---\n" + Feedback.Technical(!idea) : "");

        int sent = BooDialog.Show(owner, idea ? DialogTone.Info : DialogTone.Question, Loc.T("Send a problem or an idea"),
            Feedback.DevelopmentMode ? Loc.T("This is a development build. Copy your report or open the published version to send it.") : canSend
                ? Loc.T("The people who make BooSight read it. The more specific, the sooner it gets fixed (or built).")
                : Loc.T("This version of BooSight can't send it by itself: copy the text and paste it on BooSight's GitHub page (Issues)."),
            [new(Loc.T("Cancel"), 0), new(canSend ? Loc.T("Send") : Loc.T("Copy the text"), 1, DialogButtonKind.Primary)],
            form, cancelResult: 0, width: 560,
            confirmCancel: dialog =>
                (string.IsNullOrWhiteSpace(titleBox.Text) && string.IsNullOrWhiteSpace(textBox.Text)) ||
                BooDialog.Confirm(dialog, Loc.T("Discard this draft?"),
                    Loc.T("The title and message you wrote will be lost."), Loc.T("Discard"), Loc.T("Keep editing"), danger: true),
            busyText: canSend ? Loc.T("Sending…") : null,
            onButton: async result =>
            {
                if (result != 1) return true;
                void Fail(string why) { status.Text = why; status.Visibility = Visibility.Visible; }
                if (titleBox.Text.Trim().Length < 3) { Fail(Loc.T("Write a title (one sentence is enough).")); titleBox.Focus(); return false; }
                if (textBox.Text.Trim().Length < 5) { Fail(idea ? Loc.T("Tell us a bit about the idea.") : Loc.T("Tell us a bit about what happened.")); textBox.Focus(); return false; }
                var mail = emailBox.Text.Trim();
                if (canSend && mail.Length > 0 && (!mail.Contains('@') || mail.Length > 200)) { Fail(Loc.T("That email doesn't look valid (or leave it empty).")); emailBox.Focus(); return false; }
                if (!canSend)
                {
                    try { Clipboard.SetText(Compose()); }
                    catch { Fail(Loc.T("Couldn't copy. Try again.")); return false; }
                    return true;
                }
                status.Visibility = Visibility.Collapsed;
                var report = new Extensibility.FeedbackInfo(idea ? "idea" : "problema", titleBox.Text.Trim(), textBox.Text.Trim(),
                    mail.Length > 0 ? mail : null, technical.IsChecked == true ? Feedback.Technical(!idea) : null);
                form.IsEnabled = false;
                string? error;
                try { error = await Feedback.SendAsync(report); }
                finally { form.IsEnabled = true; }
                if (error is null) return true;
                Fail(error);
                return false;
            });
        if (sent != 1) return;
        if (canSend)
            BooDialog.Info(owner, idea ? Loc.T("Thanks for the idea!") : Loc.T("Thanks for letting us know!"),
                emailBox.Text.Trim().Length > 0 ? Loc.T("It arrived. If we need to know more, we'll email you.") : Loc.T("It arrived."),
                tone: DialogTone.Success, ok: Loc.T("You're welcome"));
        else
            BooDialog.Info(owner, Loc.T("Copied"), Feedback.DevelopmentMode ? Loc.T("This is a development build. Copy your report or open the published version to send it.") : Loc.T("Paste it into a new issue in BooSight's GitHub repository."), tone: DialogTone.Success);
    }

    private static TextBlock Label(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 12.5, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 14, 0, 5) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        return t;
    }

    /// <summary>A text box with its hint text inside while empty. Children[0] = the TextBox, [1] = the hint.</summary>
    private static Grid Box(string placeholder, bool multiline = false, string? name = null)
    {
        var box = new TextBox { Padding = new Thickness(9, 6, 9, 6), FontSize = 13.5, VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center };
        // The hint inside is separate text: the screen reader doesn't read it as the box's name.
        System.Windows.Automation.AutomationProperties.SetName(box, name ?? placeholder);
        if (multiline)
        {
            box.AcceptsReturn = true;
            box.TextWrapping = TextWrapping.Wrap;
            box.MinHeight = 120;
            box.MaxHeight = 260;
            box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        var hint = new TextBlock { Text = placeholder, FontSize = 13.5, Margin = new Thickness(12, 7, 0, 0), IsHitTestVisible = false, TextWrapping = TextWrapping.Wrap };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        box.TextChanged += (_, _) => hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        return new Grid { Children = { box, hint } };
    }
}
