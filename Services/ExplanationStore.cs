using System.Collections.ObjectModel;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows.Threading;
using Boo.Models;

namespace Boo.Services;

/// <summary>
/// Explanation store. The collection is only modified on the UI thread (via the Dispatcher),
/// because MCP calls arrive on Kestrel pool threads and WPF doesn't allow touching
/// a bound ObservableCollection from another thread.
/// </summary>
public sealed class ExplanationStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Dispatcher _ui;
    private readonly string _file;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    public ExplanationStore(Dispatcher ui, string dataDirectory)
    {
        _ui = ui;
        Directory.CreateDirectory(dataDirectory);
        _file = Path.Combine(dataDirectory, "explicaciones.json");
    }

    public ObservableCollection<Explanation> Items { get; } = [];

    /// <summary>Raised (on the UI thread) when a new explanation arrives.</summary>
    public event Action<Explanation>? ExplanationAdded;

    /// <summary>Raised (on the UI thread) when an existing explanation changes (e.g. the AI answers a question).</summary>
    public event Action<Explanation>? ExplanationUpdated;

    public void Load()
    {
        if (!File.Exists(_file)) return;
        try
        {
            var list = JsonSerializer.Deserialize<List<Explanation>>(File.ReadAllText(_file), Json) ?? [];
            foreach (var e in list.OrderByDescending(x => x.CreatedAt))
                Items.Add(e);
        }
        catch (JsonException)
        {
            // We don't lose the file: a copy is saved and we start empty (and say so, instead of just an empty list).
            File.Copy(_file, $"{_file}.corrupto-{DateTime.Now:yyyyMMddHHmmss}", overwrite: true);
            Troubles.Report(new Trouble("explanations-corrupt",
                Loc.T("The explanations file was damaged: BooSight started a new list and saved a copy next to explicaciones.json.")));
        }
    }

    public async Task AddAsync(Explanation e)
    {
        await _ui.InvokeAsync(() =>
        {
            Items.Insert(0, e);
            Glossary.Learn(e); // the concepts it carries, to the glossary
            ExplanationAdded?.Invoke(e);
        });
        await SaveAsync();
    }

    public async Task DeleteAsync(Explanation e)
    {
        await _ui.InvokeAsync(() => Items.Remove(e));
        await SaveAsync();
    }

    public async Task AskAsync(Explanation e, string text)
    {
        await _ui.InvokeAsync(() => e.Questions.Add(new Question { Text = text }));
        await SaveAsync();
    }

    /// <summary>Returns the unanswered questions and marks them as delivered to the AI.</summary>
    public async Task<IReadOnlyList<PendingQuestion>> TakePendingQuestionsAsync(string? project)
    {
        var result = await _ui.InvokeAsync(() =>
        {
            var list = new List<PendingQuestion>();
            foreach (var e in Items.Where(x => Matches(x, project)))
            foreach (var q in e.Questions.Where(q => q.Answer is null))
            {
                q.Delivered = true;
                list.Add(new PendingQuestion(q.Id, e.Id, e.Title, e.Project, q.Text));
            }
            return list;
        });

        if (result.Count > 0) await SaveAsync();
        return result;
    }

    public async Task<bool> AnswerAsync(string questionId, string answer)
    {
        var found = await _ui.InvokeAsync(() =>
        {
            foreach (var e in Items)
            {
                var q = e.Questions.FirstOrDefault(q => q.Id == questionId);
                if (q is null) continue;

                q.Answer = answer.Trim();
                q.AnsweredAt = DateTimeOffset.Now;
                q.Delivered = true;
                e.IsRead = false; // so it shows as unread again
                ExplanationUpdated?.Invoke(e);
                return true;
            }
            return false;
        });

        if (found) await SaveAsync();
        return found;
    }

    /// <summary>
    /// Only the questions the AI hasn't seen yet (and marks them as seen). They're attached to the explain_decision
    /// response: that way there's no need to call get_pending_questions just in case, and they aren't repeated on every call.
    /// </summary>
    public async Task<IReadOnlyList<PendingQuestion>> TakeNewQuestionsAsync(string? project)
    {
        // With no project nothing is handed out: «empty = all» would take the other projects' questions.
        if (string.IsNullOrWhiteSpace(project)) return [];
        var stale = DateTimeOffset.Now.AddMinutes(-15);
        var result = await _ui.InvokeAsync(() =>
        {
            var list = new List<PendingQuestion>();
            foreach (var e in Items.Where(x => Matches(x, project)))
            // New ones, and those given a while ago that are still unanswered (the session was cut or /clear was run).
            foreach (var q in e.Questions.Where(q => q.Answer is null && (!q.Delivered || q.DeliveredAt is null || q.DeliveredAt < stale)))
            {
                q.Delivered = true;
                q.DeliveredAt = DateTimeOffset.Now;
                list.Add(new PendingQuestion(q.Id, e.Id, e.Title, e.Project, q.Text));
            }
            return list;
        });
        if (result.Count > 0) await SaveAsync();
        return result;
    }

    /// <summary>The project of the explanation that question belongs to (null if it doesn't exist).</summary>
    public Task<string?> ProjectOfQuestionAsync(string questionId) =>
        _ui.InvokeAsync(() => Items.FirstOrDefault(e => e.Questions.Any(q => q.Id == questionId))?.Project).Task;

    public Task<int> CountPendingAsync(string? project) =>
        _ui.InvokeAsync(() => Items.Where(x => Matches(x, project))
                                   .Sum(e => e.Questions.Count(q => q.Answer is null && !q.Delivered))).Task;

    public Task<List<string>> RecentSummariesAsync(string? project, int limit) =>
        _ui.InvokeAsync(() => Items.Where(x => Matches(x, project))
                                   .Take(limit)
                                   .Select(e => $"[{e.CreatedAt:yyyy-MM-dd HH:mm}] ({e.Layer} · {e.Category}) {e.Title} — id {e.Id}")
                                   .ToList()).Task;

    public async Task SaveAsync()
    {
        // The lock covers snapshot + write so an older save never overwrites a newer one.
        await _ioLock.WaitAsync();
        try
        {
            var json = await _ui.InvokeAsync(() => JsonSerializer.Serialize(Items, Json));
            var tmp = _file + ".tmp";
            await File.WriteAllTextAsync(tmp, json);
            File.Move(tmp, _file, overwrite: true);
            Troubles.Resolve("save:" + _file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Disk full, file locked…: say so (with «Retry»), and don't throw: the AI mustn't resend
            // an explanation that's already in the list (it would show twice).
            BooLog.Error("save the explanations", ex);
            await _ui.InvokeAsync(() => Troubles.Report(Doctor.SaveFailed(_file, ex, () => { _ = SaveAsync(); return true; })));
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>The decisions that best match the search (see <see cref="DecisionSearch"/>).</summary>
    public async Task<IReadOnlyList<DecisionSearch.Hit>> SearchAsync(string? project, string query, int limit)
    {
        var snapshot = await _ui.InvokeAsync(() => Items.Where(x => Matches(x, project)).ToList());
        return await Task.Run(() => DecisionSearch.Search(snapshot, query, limit));
    }

    public Task<Explanation?> FindAsync(string id) =>
        _ui.InvokeAsync(() => Items.FirstOrDefault(e => string.Equals(e.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))).Task;

    private static bool Matches(Explanation e, string? project) =>
        string.IsNullOrWhiteSpace(project) || string.Equals(e.Project, project.Trim(), StringComparison.OrdinalIgnoreCase);
}
