using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Boo.Services;

namespace Boo.ViewModels;

public sealed partial class SetupViewModel : ObservableObject
{
    private readonly SettingsStore _settings;
    private int _originalPort;

    public SetupViewModel(SettingsStore settings, ExplanationStore? store = null)
    {
        _settings = settings;
        Levels = ExplanationDetail.Levels.Select(l => new DetailLevelOption(l)).ToList();
        Detail = ExplanationDetail.For(settings.Current.Detail).Key;
        RealUsage = DescribeRealUsage(store);
        _originalPort = settings.Current.Port;
        Port = settings.Current.Port.ToString();
        WhatToExplain = settings.Current.WhatToExplain;
        Rules = settings.Current.Rules;
        SubagentsExplain = settings.Current.SubagentsExplain;
        StatusMessage = "";
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(McpUrl), nameof(ClaudeCodeCommand), nameof(CodexToml), nameof(CursorJson), nameof(CurlExample), nameof(Preview))]
    public partial string Port { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Preview))]
    public partial string WhatToExplain { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Preview))]
    public partial string Rules { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; }

    /// <summary>Whether subagents also explain (off by default: the main agent explains from their reports).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Preview))]
    public partial bool SubagentsExplain { get; set; }

    // ───── Detail level ─────

    public IReadOnlyList<DetailLevelOption> Levels { get; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Preview), nameof(FixedCost))]
    public partial string Detail { get; set; }

    partial void OnDetailChanged(string value)
    {
        foreach (var l in Levels) l.IsSelected = l.Level.Key == value;
    }

    [RelayCommand]
    private void SelectLevel(DetailLevelOption? option)
    {
        if (option is null) return;
        Detail = option.Level.Key;
        StatusMessage = Loc.F("“{0}” level chosen. Press Save to apply it.", option.Level.Name);
    }

    /// <summary>What the instructions cost in each message (they're cached, so almost nothing).</summary>
    public string FixedCost =>
        Loc.F("Also, with every message the AI gets BooSight's instructions (~{0:N0} tokens) and the description of its tools (~800). ", Round(Preview.Length / 3.5)) +
        Loc.T("They go in the AI's cache: after the first message they cost a tenth, almost nothing. They're the same at all three levels.");

    /// <summary>What the saved explanations have really spent so far.</summary>
    public string? RealUsage { get; }

    private static string? DescribeRealUsage(ExplanationStore? store)
    {
        var items = store?.Items.ToList();
        if (items is null || items.Count == 0) return null;
        static int Len(string? t) => t?.Length ?? 0;
        var avg = items.Average(e => (Len(e.Title) + Len(e.Context) + Len(e.Decision) + Len(e.Reasoning) + Len(e.Alternatives) +
                                      Len(e.Tradeoffs) + Len(e.CodeSnippet) + (e.Files?.Sum(f => f.Length) ?? 0)) / 3.5 + 40);
        var like = ExplanationDetail.Levels.MinBy(l => Math.Abs(l.TokensPerExplanation - avg))!;
        return Loc.F("Your {0} saved explanations used ~{1:N0} tokens each on average: they look like the “{2}” level.", items.Count, Round(avg), like.Name);
    }

    private static int Round(double tokens) => (int)Math.Round(tokens / 10) * 10;

    /// <summary>The status message is an error (painted red instead of green).</summary>
    [ObservableProperty]
    public partial bool StatusIsError { get; set; }

    partial void OnStatusMessageChanged(string value) => StatusIsError = false;

    private int PortNumber => int.TryParse(Port, out var p) && p is > 0 and < 65536 ? p : _originalPort;

    public string McpUrl => AgentInstructions.McpUrl(PortNumber);
    public string ClaudeCodeCommand => AgentInstructions.ClaudeCodeCommand(PortNumber);
    public string CodexToml => AgentInstructions.CodexToml(PortNumber);
    public string CursorJson => AgentInstructions.CursorJson(PortNumber);
    public string CurlExample => AgentInstructions.CurlExample(PortNumber);

    /// <summary>Exactly what the AI will receive: the MCP server instructions (the same as get_rules returns, and more).</summary>
    public string Preview => AgentInstructions.ServerInstructions(Build());

    private AppSettings Build()
    {
        // Whatever isn't edited in the Setup (APIs, recent projects…) is kept as is.
        var s = _settings.Current.Copy();
        s.Port = PortNumber;
        s.WhatToExplain = WhatToExplain;
        s.Rules = Rules;
        s.Detail = Detail;
        s.SubagentsExplain = SubagentsExplain;
        return s;
    }

    [RelayCommand]
    private void Save()
    {
        // An invalid port used to say «Saved» while silently keeping the previous one.
        if (!int.TryParse(Port, out var port) || port is < 1 or > 65535)
        {
            StatusMessage = Loc.T("The port must be a number between 1 and 65535.");
            StatusIsError = true;
            return;
        }
        _settings.Save(Build());
        if (PortNumber != _originalPort)
        {
            // Connected projects and AIs now point to the new port; otherwise they would keep talking to the old one.
            Doctor.RepointPort(_originalPort, PortNumber, _settings.Current);
            _originalPort = PortNumber;
            StatusMessage = Loc.T("Saved. Restart BooSight so it uses the new port.");
            return;
        }

        // Already connected projects update themselves (only BooSight's block in their CLAUDE.md/AGENTS.md/GEMINI.md).
        int projects = ProjectConnector.RefreshKnownProjects(_settings.Current);
        StatusMessage = projects switch
        {
            0 => Loc.T("Saved. AIs read the new rules when they start their next task."),
            1 => Loc.T("Saved. Updated CLAUDE.md/AGENTS.md in 1 connected project."),
            _ => Loc.F("Saved. Updated CLAUDE.md/AGENTS.md in {0} connected projects.", projects),
        };
    }

    /// <summary>Projects BooSight knows: the ones open in its editor and the last one chosen when connecting.</summary>
    [RelayCommand]
    private void RestoreDefaults()
    {
        if (!Views.BooDialog.Confirm(null, Loc.T("Go back to the default texts?"),
                Loc.T("“What to explain” and “Rules” go back to the defaults. What you wrote is lost when you save."), Loc.T("Restore"), danger: true)) return;

        WhatToExplain = AppSettings.DefaultWhatToExplain;
        Rules = AppSettings.DefaultRules;
        StatusMessage = Loc.T("Restored (not saved yet).");
    }

    [RelayCommand]
    private void ConnectProject()
    {
        Save();
        ProjectConnectFlow.Run(_settings);
    }

    [RelayCommand]
    private void ExportGuide()
    {
        _settings.Save(Build());

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.T("Save the file for the AI"),
            FileName = AiGuideExporter.DefaultFileName,
            Filter = Loc.T("HTML page (*.html)|*.html"),
            DefaultExt = ".html",
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            AiGuideExporter.Export(_settings.Current, dialog.FileName);
            StatusMessage = Loc.F("File saved: {0}", dialog.FileName);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{dialog.FileName}\""));
        }
        catch (Exception ex)
        {
            StatusMessage = Loc.F("Couldn't save the file: {0}.", Doctor.Why(ex));
            StatusIsError = true;
        }
    }

    [RelayCommand]
    private void Copy(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            Clipboard.SetText(text);
            StatusMessage = Loc.T("Copied to the clipboard.");
        }
        catch (Exception ex)
        {
            StatusMessage = Loc.F("Couldn't copy: {0}.", Doctor.Why(ex));
            StatusIsError = true;
        }
    }
}

/// <summary>A card in the detail level picker, with its estimated usage already calculated.</summary>
public sealed partial class DetailLevelOption(DetailLevel level) : ObservableObject
{
    public DetailLevel Level { get; } = level;
    [ObservableProperty] public partial bool IsSelected { get; set; }

    public string ExampleTitle => ExplanationDetail.ExampleTitle;
    public string PerExplanation => $"~{Level.TokensPerExplanation:N0}";
    public string PerTaskCount => Level.MinPerTask == Level.MaxPerTask ? $"{Level.MaxPerTask}" : $"{Level.MinPerTask}–{Level.MaxPerTask}";

    private int PerTaskTokens => Level.TokensPerExplanation * (Level.MinPerTask + Level.MaxPerTask) / 2;
    public string PerTask => $"~{(int)Math.Round(PerTaskTokens / 50.0) * 50:N0}";

    /// <summary>How much more the AI writes in a typical task because of the explanations.</summary>
    public string Extra => $"+{Math.Max(1, (int)Math.Round(100.0 * PerTaskTokens / ExplanationDetail.TypicalTaskTokens))} %";
}
