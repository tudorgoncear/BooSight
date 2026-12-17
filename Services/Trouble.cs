using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Boo.Services;

/// <summary>
/// Something that failed, told in one sentence, with the fix one click away (if there is one) and a way to keep working
/// meanwhile. Shown by each window's notice bar (<see cref="Controls.TroubleBar"/>).
/// </summary>
public sealed partial class Trouble : ObservableObject
{
    /// <param name="id">The same problem twice is just one («port», «wsl»…).</param>
    /// <param name="message">What's happening, in one sentence and without jargon.</param>
    /// <param name="fixLabel">The fix button («Use 3940»). Null if it can't be fixed from here.</param>
    /// <param name="fix">Applies the fix. Returns null if it went well, or the sentence saying what's left («Restart Windows to finish»).</param>
    public Trouble(string id, string message, string? fixLabel = null, Func<IProgress<string>, Task<string?>>? fix = null)
    {
        Id = id;
        Message = message;
        FixLabel = fixLabel;
        _fix = fix;
    }

    private readonly Func<IProgress<string>, Task<string?>>? _fix;

    public string Id { get; }
    [ObservableProperty] public partial string Message { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanFix))] public partial string? FixLabel { get; set; }
    /// <summary>The technical part (the error as is), folded below for whoever wants to see it.</summary>
    public string? Detail { get; init; }
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DetailLabel))] public partial bool ShowDetail { get; set; }
    public string DetailLabel => ShowDetail ? Loc.T("Hide technical details") : Loc.T("See technical details");

    [RelayCommand]
    private void ToggleDetail() => ShowDetail = !ShowDetail;

    [RelayCommand]
    private void CopyDetail()
    {
        try { Clipboard.SetText(Detail ?? Message); Status = Loc.T("Copied."); }
        catch (System.Runtime.InteropServices.COMException) { /* portapapeles ocupado por otro programa */ }
    }
    /// <summary>Not a failure but a notice (painted neutral): «the AI saved the handoff»…</summary>
    public bool IsInfo { get; init; }

    /// <summary>A second button: carry on another way meanwhile («Use PowerShell»), see how to do it by hand…</summary>
    public string? AltLabel { get; init; }
    public Action? Alt { get; init; }

    /// <summary>What happens while it's being fixed («Downloading… 12 of 130 MB»), or how it ended.</summary>
    [ObservableProperty] public partial string? Status { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanFix))] public partial bool IsFixing { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanFix))] public partial bool IsDone { get; set; }
    public bool CanFix => _fix is not null && FixLabel is not null && !IsFixing && !IsDone;
    public bool HasAlt => Alt is not null && AltLabel is not null;

    [RelayCommand]
    private async Task FixAsync()
    {
        if (_fix is null || IsFixing) return;
        IsFixing = true;
        Status = Loc.T("Fixing…");
        try
        {
            var left = await _fix(new Progress<string>(s => Status = s));
            if (left is null)
            {
                IsDone = true;
                Status = Loc.T("Fixed.");
                Troubles.Resolve(Id);
                return;
            }
            // Not fully done: say what's missing, without offering the same thing again.
            Message = left;
            Status = null;
            FixLabel = null;
        }
        catch (Exception ex)
        {
            BooLog.Error($"arreglar «{Id}»", ex);
            Status = Loc.T("It didn't work: ") + Short(ex.Message);
        }
        finally { IsFixing = false; }
    }

    [RelayCommand]
    private void RunAlt()
    {
        Alt?.Invoke();
        Troubles.Resolve(Id);
    }

    [RelayCommand]
    private void Dismiss() => Troubles.Resolve(Id);

    internal static string Short(string s)
    {
        s = s.ReplaceLineEndings(" ").Trim();
        return s.Length > 160 ? s[..157] + Loc.T("…") : s;
    }
}

/// <summary>The problems open right now. Visible in every window; fixed in one, gone from all.</summary>
public static class Troubles
{
    public static ObservableCollection<Trouble> Active { get; } = [];

    /// <summary>Shows it (if it was already there, replaces it with the new one). Can be called from any thread.</summary>
    public static void Report(Trouble t)
    {
        BooLog.Info($"problema «{t.Id}»: {t.Message}{(t.Detail is null ? "" : " · " + t.Detail)}");
        OnUi(() =>
        {
            var old = Active.FirstOrDefault(x => x.Id == t.Id);
            if (old is not null)
            {
                if (old.IsFixing) return; // already being fixed
                Active[Active.IndexOf(old)] = t;
            }
            else Active.Insert(0, t);
        });
    }

    public static void Resolve(string id) => OnUi(() =>
    {
        if (Active.FirstOrDefault(x => x.Id == id) is { } t) Active.Remove(t);
    });

    public static bool Has(string id) => Active.Any(x => x.Id == id);

    /// <summary>
    /// A failure with no fix from here: the sentence for you and the technical error folded below. Instead of a MessageBox
    /// with the raw exception message.
    /// </summary>
    public static void Tell(string sentence, Exception? ex = null, string? id = null) =>
        Report(new Trouble(id ?? sentence, sentence) { Detail = ex is null ? null : $"{ex.GetType().Name}: {ex.Message}" });

    private static void OnUi(Action a)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) a(); else d.BeginInvoke(a);
    }
}
