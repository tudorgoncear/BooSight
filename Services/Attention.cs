using System.IO;
using System.Text.Json;
using Boo.Models;

namespace Boo.Services;

/// <summary>
/// When BooSight may interrupt you. The rule: only what needs a decision from you (a permission, a security risk,
/// the answer to something you asked). Everything else arrives quietly in the explanations list, to look at whenever you like.
///
/// - Focus mode (Ctrl+Alt+M): nothing interrupts until you turn it off; when you do, a summary of what arrived.
/// - Self-adjusting detail: if many explanations of one type (layer + kind, e.g. «Frontend · Code») arrive and
///   you almost never open any, BooSight stops highlighting them: they arrive already read and without notice. It can be undone.
/// Saved in %LocalAppData%\BooSight\atencion.json.
/// </summary>
public static class Attention
{
    private const int MinArrived = 8;       // with fewer, there isn't enough to know what interests you
    private const double MinOpenRate = 0.15; // you open fewer than 1 in 7: no point highlighting them

    private sealed class Saved
    {
        public bool Focus { get; set; }
        public Dictionary<string, int[]> Interest { get; set; } = []; // clave → [llegadas, abiertas]
        public List<string> AlwaysHighlight { get; set; } = [];
    }

    private static string? _file;
    private static Saved _s = new();
    private static readonly object Gate = new();
    private static int _heldExplanations, _heldAnswers, _heldPermissions, _heldDone;

    /// <summary>Focus mode or what's highlighted changed (on whatever thread).</summary>
    public static event Action? Changed;

    public static void Init(string dataDirectory)
    {
        _file = Path.Combine(dataDirectory, "atencion.json");
        try { if (File.Exists(_file)) _s = JsonSerializer.Deserialize<Saved>(File.ReadAllText(_file)) ?? new(); }
        catch (JsonException) { _s = new(); }
    }

    private static void Save()
    {
        if (_file is null) return;
        try { lock (Gate) File.WriteAllText(_file, JsonSerializer.Serialize(_s)); }
        catch (IOException) { }
    }

    // ───────────── Focus mode ─────────────

    public static bool Focus => _s.Focus;

    /// <summary>Turns focus mode on or off. When turning it off, returns the summary of what waited («3 explanations…»), or null.</summary>
    public static string? SetFocus(bool on)
    {
        string? summary = null;
        lock (Gate)
        {
            if (_s.Focus == on) return null;
            _s.Focus = on;
            if (!on)
            {
                var parts = new List<string>();
                if (_heldPermissions > 0) parts.Add(_heldPermissions == 1 ? Loc.T("1 permission waiting") : Loc.F("{0} permissions waiting", _heldPermissions));
                if (_heldDone > 0) parts.Add(_heldDone == 1 ? Loc.T("1 task finished") : Loc.F("{0} tasks finished", _heldDone));
                if (_heldAnswers > 0) parts.Add(_heldAnswers == 1 ? Loc.T("1 answer to your questions") : Loc.F("{0} answers to your questions", _heldAnswers));
                if (_heldExplanations > 0) parts.Add(_heldExplanations == 1 ? Loc.T("1 explanation") : Loc.F("{0} explanations", _heldExplanations));
                summary = parts.Count == 0 ? null : Loc.T("While you were in focus mode: ") + Join(parts) + ".";
            }
            _heldExplanations = _heldAnswers = _heldPermissions = _heldDone = 0;
        }
        Save();
        Changed?.Invoke();
        return summary;
    }

    public static string? ToggleFocus() => SetFocus(!Focus);

    // ───────────── Should I interrupt? ─────────────

    /// <summary>A new explanation: does it deserve a notice (notification, flash, bubble)? Only security risks.</summary>
    public static bool ShouldInterrupt(Explanation e)
    {
        if (Focus) { lock (Gate) _heldExplanations++; return false; }
        return e.Category == "seguridad" && !IsQuiet(e);
    }

    /// <summary>Is it shown with the ghost's bubble (inside BooSight, silent)? Yes, except in focus mode or if you don't care about that type.</summary>
    public static bool ShouldHighlight(Explanation e) => !Focus && !IsQuiet(e);

    /// <summary>The AI answered a question of yours: you were waiting, so it does notify (except in focus mode).</summary>
    public static bool ShouldInterruptAnswer()
    {
        if (Focus) { lock (Gate) _heldAnswers++; return false; }
        return true;
    }

    /// <summary>A long task finished while you weren't looking: you were expecting it, so notify (except in focus mode).</summary>
    public static bool ShouldInterruptDone()
    {
        if (Focus) { lock (Gate) _heldDone++; return false; }
        return true;
    }

    /// <summary>The AI asks for permission and is stopped waiting for you: notify (except in focus mode, where it stays in the chat).</summary>
    public static bool ShouldInterruptPermission()
    {
        if (Focus) { lock (Gate) _heldPermissions++; return false; }
        return true;
    }

    // ───────────── What interests you ─────────────

    public static string KeyOf(Explanation e) => $"{e.Layer}/{e.Category}";
    public static string LabelOf(string key)
    {
        var p = key.Split('/');
        return p.Length < 2 ? key : $"{Layers.Get(p[0]).Label} · {Categories.Get(p[1]).Label}";
    }

    public static void Arrived(Explanation e) => Count(e, 0);
    public static void Opened(Explanation e) => Count(e, 1);

    private static void Count(Explanation e, int i)
    {
        lock (Gate)
        {
            var k = KeyOf(e);
            if (!_s.Interest.TryGetValue(k, out var c)) _s.Interest[k] = c = [0, 0];
            c[i]++;
            if (i == 1 && c[1] > c[0]) c[0] = c[1];
        }
        Save();
    }

    /// <summary>Is it a type you almost never open? Then it isn't highlighted.</summary>
    public static bool IsQuiet(Explanation e)
    {
        lock (Gate)
        {
            var k = KeyOf(e);
            if (_s.AlwaysHighlight.Contains(k) || e.Category == "seguridad") return false;
            return _s.Interest.TryGetValue(k, out var c) && c[0] >= MinArrived && c[1] < c[0] * MinOpenRate;
        }
    }

    /// <summary>The types BooSight currently highlights less («Frontend · Code»).</summary>
    public static List<string> QuietKeys()
    {
        lock (Gate)
            return [.. _s.Interest.Where(kv => !_s.AlwaysHighlight.Contains(kv.Key) && !kv.Key.EndsWith("/seguridad")
                                               && kv.Value[0] >= MinArrived && kv.Value[1] < kv.Value[0] * MinOpenRate)
                              .Select(kv => kv.Key)];
    }

    /// <summary>Highlight again all the types BooSight had silenced.</summary>
    public static void HighlightAll()
    {
        lock (Gate)
            foreach (var k in QuietKeysUnlocked()) if (!_s.AlwaysHighlight.Contains(k)) _s.AlwaysHighlight.Add(k);
        Save();
        Changed?.Invoke();
    }

    private static IEnumerable<string> QuietKeysUnlocked() =>
        _s.Interest.Where(kv => kv.Value[0] >= MinArrived && kv.Value[1] < kv.Value[0] * MinOpenRate).Select(kv => kv.Key).ToList();

    private static string Join(List<string> parts) =>
        parts.Count == 1 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + " y " + parts[^1];
}
