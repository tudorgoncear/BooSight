using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Boo.Models;

/// <summary>A decision explained by an AI.</summary>
public sealed partial class Explanation : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>«martes 25/11/2026 20:52» / «Tuesday 11/25/2026 20:52», in the interface language.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string CreatedAtText => CreatedAt.LocalDateTime.ToString(Loc.T("dddd MM/dd/yyyy HH:mm"), Loc.Culture);
    public string Project { get; set; } = "";
    public string Agent { get; set; } = "";
    public string Category { get; set; } = "otro";
    /// <summary>frontend | backend | fullstack | infraestructura | sin-indicar (stored keys)</summary>
    public string Layer { get; set; } = "sin-indicar";
    public string Title { get; set; } = "";

    /// <summary>What the screen reader reads in lists; says whether it's unread (the coloured dot can't be heard).</summary>
    public override string ToString() => IsRead ? Title : Loc.F("{0}, unread", Title);

    /// <summary>What problem or situation there was.</summary>
    public string? Context { get; set; }
    /// <summary>What was decided / done.</summary>
    public string Decision { get; set; } = "";
    /// <summary>The why. The most important part.</summary>
    public string Reasoning { get; set; } = "";
    public string? Alternatives { get; set; }
    public string? Tradeoffs { get; set; }
    public List<string> Files { get; set; } = [];
    /// <summary>Where the decision's code ended up: «path:12-24». For the editor's «blame of the why».</summary>
    public List<string> Lines { get; set; } = [];
    /// <summary>Technical concepts the decision uses, as «Name: one-sentence definition» (learning mode).</summary>
    public List<string> Concepts { get; set; } = [];
    public string? CodeSnippet { get; set; }
    public string? CodeLanguage { get; set; }

    public ObservableCollection<Question> Questions { get; set; } = [];

    [ObservableProperty]
    public partial bool IsRead { get; set; }

    public static Explanation Create(ExplanationInput input, string? fallbackAgent) => new()
    {
        Project = Clean(input.Project) ?? "sin-proyecto",
        Agent = Clean(input.Agent) ?? Clean(fallbackAgent) ?? Loc.T("AI"),
        Category = Categories.Normalize(input.Category),
        Layer = Layers.Normalize(input.Layer),
        Title = Clean(input.Title) ?? Loc.T("(untitled)"),
        Context = Clean(input.Context),
        Decision = Clean(input.Decision) ?? "",
        Reasoning = Clean(input.Reasoning) ?? "",
        Alternatives = Clean(input.Alternatives),
        Tradeoffs = Clean(input.Tradeoffs),
        Files = input.Files?.Select(Clean).OfType<string>().ToList() ?? [],
        Lines = input.Lines?.Select(Clean).OfType<string>().ToList() ?? [],
        Concepts = input.Concepts?.Select(Clean).OfType<string>().ToList() ?? [],
        CodeSnippet = string.IsNullOrWhiteSpace(input.CodeSnippet) ? null : input.CodeSnippet.TrimEnd(),
        CodeLanguage = Clean(input.CodeLanguage),
    };

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

/// <summary>A question the developer asks the AI about an explanation.</summary>
public sealed partial class Question : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public DateTimeOffset AskedAt { get; set; } = DateTimeOffset.Now;
    public string Text { get; set; } = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusText))]
    public partial bool Delivered { get; set; }

    /// <summary>When it was given to the AI. If a while passes with no answer (a /clear, an Esc…), it's given again.</summary>
    public DateTimeOffset? DeliveredAt { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusText))]
    public partial string? Answer { get; set; }

    [ObservableProperty]
    public partial DateTimeOffset? AnsweredAt { get; set; }

    [JsonIgnore]
    public string StatusText =>
        Answer is not null ? Loc.T("Answered") :
        Delivered ? Loc.T("The AI has read it, waiting for an answer…") :
        Loc.T("Pending: the AI will see it the next time it checks");
}

/// <summary>Input data (MCP or REST).</summary>
public sealed record ExplanationInput(
    string Project,
    string Title,
    string Category,
    string? Context,
    string Decision,
    string Reasoning,
    string? Alternatives = null,
    string? Tradeoffs = null,
    string[]? Files = null,
    string? CodeSnippet = null,
    string? CodeLanguage = null,
    string? Agent = null,
    string? Layer = null,
    string[]? Lines = null,
    string[]? Concepts = null);

public sealed record PendingQuestion(string QuestionId, string ExplanationId, string ExplanationTitle, string Project, string Question);
