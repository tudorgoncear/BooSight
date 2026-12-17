using System.Windows;
using System.Windows.Input;
using Boo.Extensibility;
using Boo.Services;

namespace Boo.Views;

/// <summary>Your account: sign in or out, your plan and the plans. Done by the extension that sets the account.</summary>
public partial class AccountWindow : Window
{
    private CancellationTokenSource? _signIn;

    public AccountWindow(string? needs)
    {
        InitializeComponent();
        if (needs is not null)
        {
            NeedsText.Text = Loc.F("“{0}” is part of the paid plans. Sign in with an account that includes it, or see the plans.", needs);
            NeedsBox.Visibility = Visibility.Visible;
        }
        Accounts.Changed += Refresh;
        Closed += (_, _) => { Accounts.Changed -= Refresh; _signIn?.Cancel(); };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Refresh();
    }

    public static void Open(Window? owner, string? needs = null)
    {
        var w = new AccountWindow(needs) { Owner = owner is { IsLoaded: true } ? owner : Application.Current.MainWindow };
        w.Show();
    }

    private void Refresh()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(Refresh); return; }
        var a = Accounts.Current ?? Accounts.None.Instance;
        PlanText.Text = a.Plan switch
        {
            Plan.Pro => Loc.T("Pro plan"),
            Plan.Team => Loc.T("Team plan"),
            Plan.Enterprise => Loc.T("Enterprise plan"),
            _ => Loc.T("Free plan"),
        };
        WhoText.Text = a.SignedIn ? a.Email ?? Loc.T("Signed in.") : Loc.T("Not signed in");
        CopyEmail.Visibility = a.SignedIn && !string.IsNullOrWhiteSpace(a.Email) ? Visibility.Visible : Visibility.Collapsed;
        PlansButton.Visibility = Accounts.Available ? Visibility.Visible : Visibility.Collapsed;
        PlanDetail.Text = !Accounts.Available
            ? Loc.T("This is the open-source version of BooSight: everything in it is free and needs no account. The paid plans are in the version from boosight.com.")
            : a.Plan == Plan.Free
                ? Loc.T("You can use the editor, terminal and change review without an account.")
                : a.ValidUntil is { } until
                    ? until > DateTime.UtcNow
                        ? Loc.F("You can use this plan offline until {0:MMM d, yyyy}.", until.ToLocalTime())
                        : Loc.T("Connect to the internet to verify your plan again.")
                    : "";
        PlanDetail.Visibility = PlanDetail.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        DoneButton.Visibility = !Accounts.Available || a.SignedIn ? Visibility.Visible : Visibility.Collapsed;
        SignInButton.Visibility = Accounts.Available && !a.SignedIn && _signIn is null ? Visibility.Visible : Visibility.Collapsed;
        CancelLogin.Visibility = _signIn is not null && !a.SignedIn ? Visibility.Visible : Visibility.Collapsed;
        SignOutButton.Visibility = a.SignedIn ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void SignIn_Click(object sender, RoutedEventArgs e)
    {
        if (_signIn is not null || Accounts.Current is not { SignedIn: false } account) return;
        using var request = new CancellationTokenSource();
        _signIn = request;
        Refresh();
        CancelLogin.IsEnabled = true;
        StatusText.Visibility = Visibility.Visible;
        StatusText.Text = Loc.T("Opening the sign-in page in your browser…");
        LoginLoader.IsBusy = true;
        string? error;
        try
        {
            error = await account.SignInAsync(code =>
            {
                if (request.IsCancellationRequested) return;
                CodeText.Text = code;
                CodeBox.Visibility = Visibility.Visible;
                StatusText.Text = Loc.T("Waiting for you to confirm in the browser…");
            }, request.Token);
        }
        catch (OperationCanceledException) { error = Loc.T("Cancelled."); }
        catch (Exception ex) { error = Services.Doctor.Why(ex); }
        finally
        {
            _signIn = null;
            LoginLoader.IsBusy = false;
            CodeBox.Visibility = Visibility.Collapsed;
            CodeText.Text = "";
        }
        if (!IsVisible) return;
        StatusText.Text = error ?? Loc.T("Signed in.");
        Refresh();
        if (error is null) { Activate(); Focus(); } // back to BooSight from the browser
    }

    private void Done_Click(object sender, RoutedEventArgs e) => Close();

    private void CancelLogin_Click(object sender, RoutedEventArgs e)
    {
        CancelLogin.IsEnabled = false;
        _signIn?.Cancel();
    }

    private void CopyEmail_Click(object sender, RoutedEventArgs e)
    {
        if (Accounts.Current is not { SignedIn: true, Email: { } email }) return;
        try
        {
            Clipboard.SetText(email);
            StatusText.Text = Loc.T("Email address copied.");
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            StatusText.Text = Loc.T("Couldn't copy. Try again.");
        }
        StatusText.Visibility = Visibility.Visible;
    }

    private void SignOut_Click(object sender, RoutedEventArgs e)
    {
        if (Accounts.Current is not { SignedIn: true } account) return;
        if (!BooDialog.Confirm(this, Loc.T("Sign out of BooSight?"),
            Loc.T("You’ll need to sign in again to use your account on this computer."),
            Loc.T("Sign out"))) return;
        account.SignOut();
        StatusText.Visibility = Visibility.Visible;
        StatusText.Text = Loc.T("You've signed out.");
    }

    private void Plans_Click(object sender, RoutedEventArgs e) => Accounts.Current?.OpenPlans();
}
