using System.IO;
using System.Text.Json;
using System.Windows;

namespace Boo.Workspace;

/// <summary>
/// See the result instantly: when a web file changes, before reloading a «fingerprint» is taken of what's
/// on the page (text, colours, sizes of each element) and where you were is noted. On reload it goes back to that same
/// spot, compares and marks on the page itself what's new and what changed (a yellow box that fades),
/// on desktop or on the panel's phone. On top, a notice: «3 changes · styles.css», with «See» to jump to the first.
/// </summary>
public partial class BrowserView
{
    private string? _beforeReload;              // fingerprint from before (JSON)
    private readonly HashSet<string> _changedFiles = new(StringComparer.OrdinalIgnoreCase);
    private string[] _lastFiles = [];
    private bool _pendingCompare;
    private readonly System.Windows.Threading.DispatcherTimer _badgeTimer = new() { Interval = TimeSpan.FromSeconds(8) };

    private void InitChanges()
    {
        _badgeTimer.Tick += (_, _) => { _badgeTimer.Stop(); ChangesBadge.Visibility = Visibility.Collapsed; };
    }

    /// <summary>Called by the file watcher: which file changed (to say «because of styles.css»).</summary>
    private void NoteChangedFile(string path)
    {
        lock (_changedFiles) _changedFiles.Add(Path.GetFileName(path));
    }

    /// <summary>Reloads, but first takes the page's fingerprint so it can say what changed.</summary>
    private async Task ReloadWithChangesAsync()
    {
        var generation = _reloadGeneration;
        var source = Web.Source;
        if (!_webReady || !IsVisible || source == null || !IsLocal(source)) return;
        try
        {
            if (Web.CoreWebView2 is not { } core) return;
            var raw = await core.ExecuteScriptAsync(SnapshotJs);
            if (generation != _reloadGeneration || source != Web.Source) return;
            _beforeReload = JsonSerializer.Deserialize<string>(raw);
        }
        catch (Exception) { _beforeReload = null; } // page half-loaded or with errors: reload without comparing
        if (generation != _reloadGeneration || source != Web.Source || !IsVisible) return;
        lock (_changedFiles) { _lastFiles = [.. _changedFiles]; _changedFiles.Clear(); }
        _pendingCompare = _beforeReload is not null;
        if (!TryReloadPage()) _pendingCompare = false;
    }

    private int _reloadGeneration;
    private bool TryReloadPage()
    {
        try
        {
            if (!_webReady || Web.CoreWebView2 is not { } core) return false;
            core.Reload();
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return false; // The control was closed while the reload was being prepared.
        }
    }

    /// <summary>Finished loading after a reload due to changes: go back to the spot, compare and mark.</summary>
    private async Task CompareAfterReloadAsync()
    {
        if (!_pendingCompare || _beforeReload is null) return;
        _pendingCompare = false;
        var before = _beforeReload;
        _beforeReload = null;
        try
        {
            await Task.Delay(350); // let it paint (fonts, images, the framework mounting the page)
            var raw = await Web.CoreWebView2.ExecuteScriptAsync(CompareJs.Replace("__BEFORE__", JsonSerializer.Serialize(before)).Replace("__NEW__", JsonSerializer.Serialize(Loc.T("New@@m"))).Replace("__CHANGED__", JsonSerializer.Serialize(Loc.T("Changed"))));
            var json = JsonSerializer.Deserialize<string>(raw);
            if (json is null) return;
            using var doc = JsonDocument.Parse(json);
            int added = doc.RootElement.GetProperty("added").GetInt32();
            int changed = doc.RootElement.GetProperty("changed").GetInt32();
            int removed = doc.RootElement.GetProperty("removed").GetInt32();
            ShowChangesBadge(added, changed, removed);
        }
        catch (Exception ex) { Services.BooLog.Error("comparar tras recargar", ex); }
    }

    private void ShowChangesBadge(int added, int changed, int removed)
    {
        var parts = new List<string>();
        if (changed > 0) parts.Add(changed == 1 ? Loc.T("1 change") : Loc.F("{0} changes", changed));
        if (added > 0) parts.Add(added == 1 ? Loc.T("1 new element") : Loc.F("{0} new elements", added));
        if (removed > 0) parts.Add(removed == 1 ? Loc.T("1 removed") : Loc.F("{0} removed", removed));
        var what = parts.Count == 0 ? Loc.T("Reloaded: no visible change") : string.Join(" · ", parts);
        var files = _lastFiles.Length == 0 ? "" : " · " + (_lastFiles.Length <= 2 ? string.Join(", ", _lastFiles) : Loc.F("{0} and {1} more", _lastFiles[0], _lastFiles.Length - 1));
        ChangesText.Text = what + files;
        ChangesGo.Visibility = parts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ChangesBadge.Visibility = Visibility.Visible;
        _badgeTimer.Stop();
        _badgeTimer.Start();
    }

    /// <summary>«See»: takes the page to the first change and marks it again.</summary>
    private async void ChangesGo_Click(object sender, RoutedEventArgs e)
    {
        _badgeTimer.Stop();
        ChangesBadge.Visibility = Visibility.Collapsed;
        try { await Web.CoreWebView2.ExecuteScriptAsync(GoToFirstJs); } catch (Exception) { }
    }

    // The fingerprint: for each visible element, its «path» in the page and what's visible of it.
    private const string SnapshotJs = """
        (() => {
          const out = {}; let n = 0;
          const skip = new Set(['SCRIPT','STYLE','LINK','META','NOSCRIPT','TEMPLATE','HEAD','TITLE']);
          const key = e => { const p = []; for (let x = e; x && x !== document.body; x = x.parentElement) {
              let i = 0, s = x; while ((s = s.previousElementSibling)) if (s.tagName === x.tagName) i++;
              p.unshift(x.tagName + (x.id ? '#' + x.id : '') + ':' + i); } return p.join('>'); };
          for (const e of (document.body ? document.body.querySelectorAll('*') : [])) {
            if (n > 5000) break;
            if (skip.has(e.tagName) || e.id === '__boo_changes') continue;
            const r = e.getBoundingClientRect(); if (r.width < 2 || r.height < 2) continue;
            n++;
            const cs = getComputedStyle(e);
            let t = ''; for (const c of e.childNodes) if (c.nodeType === 3) t += c.data;
            out[key(e)] = [t.trim().slice(0, 300), cs.color, cs.backgroundColor, cs.backgroundImage.slice(0, 120), cs.fontSize, cs.fontWeight,
              cs.fontFamily.slice(0, 60), cs.borderTopColor + ' ' + cs.borderTopWidth, cs.borderRadius, cs.boxShadow === 'none' ? '' : cs.boxShadow,
              cs.opacity, e.getAttribute('src') || '', e.getAttribute('value') || '', e.getAttribute('placeholder') || '',
              cs.padding, cs.gap, cs.textAlign, cs.display].join('|');
          }
          return JSON.stringify({ x: scrollX, y: scrollY, els: out });
        })()
        """;

    // Compares with the previous fingerprint, goes back to the same spot and draws the boxes.
    private const string CompareJs = """
        (() => {
          const before = JSON.parse(__BEFORE__);
          window.scrollTo(before.x, before.y);
          const old = before.els, now = {}, nodes = {};
          const skip = new Set(['SCRIPT','STYLE','LINK','META','NOSCRIPT','TEMPLATE','HEAD','TITLE']);
          const key = e => { const p = []; for (let x = e; x && x !== document.body; x = x.parentElement) {
              let i = 0, s = x; while ((s = s.previousElementSibling)) if (s.tagName === x.tagName) i++;
              p.unshift(x.tagName + (x.id ? '#' + x.id : '') + ':' + i); } return p.join('>'); };
          let n = 0;
          for (const e of (document.body ? document.body.querySelectorAll('*') : [])) {
            if (n > 5000) break;
            if (skip.has(e.tagName)) continue;
            const r = e.getBoundingClientRect(); if (r.width < 2 || r.height < 2) continue;
            n++;
            const cs = getComputedStyle(e);
            let t = ''; for (const c of e.childNodes) if (c.nodeType === 3) t += c.data;
            const k = key(e);
            nodes[k] = e;
            now[k] = [t.trim().slice(0, 300), cs.color, cs.backgroundColor, cs.backgroundImage.slice(0, 120), cs.fontSize, cs.fontWeight,
              cs.fontFamily.slice(0, 60), cs.borderTopColor + ' ' + cs.borderTopWidth, cs.borderRadius, cs.boxShadow === 'none' ? '' : cs.boxShadow,
              cs.opacity, e.getAttribute('src') || '', e.getAttribute('value') || '', e.getAttribute('placeholder') || '',
              cs.padding, cs.gap, cs.textAlign, cs.display].join('|');
          }
          // New: only the topmost of each new block. Changed: what changed itself (not just because it moved).
          const added = [], changed = [];
          for (const k in now) {
            if (!(k in old)) { const parent = k.slice(0, k.lastIndexOf('>')); if (!parent || parent in old) added.push(k); continue; }
            if (old[k] !== now[k]) changed.push(k);
          }
          let removed = 0;
          for (const k in old) if (!(k in now)) { const parent = k.slice(0, k.lastIndexOf('>')); if (!parent || parent in now) removed++; }
          // If parent and child change at once (an inherited colour), only the outer one is marked.
          const changedSet = new Set(changed);
          const outer = changed.filter(k => { for (let p = k; p.includes('>'); ) { p = p.slice(0, p.lastIndexOf('>')); if (changedSet.has(p)) return false; } return true; });

          let box = document.getElementById('__boo_changes'); if (box) box.remove();
          box = document.createElement('div'); box.id = '__boo_changes';
          box.style.cssText = 'position:absolute;left:0;top:0;width:0;height:0;z-index:2147483647;pointer-events:none';
          document.body.appendChild(box);
          const marks = [];
          const mark = (k, label) => {
            const e = nodes[k]; if (!e) return;
            const r = e.getBoundingClientRect();
            const d = document.createElement('div');
            d.style.cssText = `position:absolute;left:${r.left + scrollX - 3}px;top:${r.top + scrollY - 3}px;width:${r.width + 6}px;height:${r.height + 6}px;` +
              'border:2px solid #F2D541;background:rgba(242,213,65,.13);border-radius:8px;box-shadow:0 0 0 4px rgba(242,213,65,.18);' +
              'transition:opacity .8s ease;opacity:1';
            const tag = document.createElement('span');
            tag.textContent = label;
            tag.style.cssText = 'position:absolute;left:-2px;top:-22px;background:#F2D541;color:#16181D;font:700 11px/1 system-ui,sans-serif;padding:4px 7px;border-radius:6px;white-space:nowrap';
            d.appendChild(tag); box.appendChild(d); marks.push(r.top + scrollY);
          };
          added.slice(0, 15).forEach(k => mark(k, __NEW__));
          outer.slice(0, 15).forEach(k => mark(k, __CHANGED__));
          window.__booFirstChange = marks.length ? Math.min(...marks) : null;
          setTimeout(() => { for (const d of box.children) d.style.opacity = '0'; }, 4500);
          setTimeout(() => box.remove(), 9000);
          return JSON.stringify({ added: added.length, changed: outer.length, removed });
        })()
        """;

    private const string GoToFirstJs = """
        (() => {
          const y = window.__booFirstChange; if (y == null) return;
          window.scrollTo({ top: Math.max(0, y - 120), behavior: 'smooth' });
          const box = document.getElementById('__boo_changes'); if (box) { for (const d of box.children) d.style.opacity = '1'; setTimeout(() => { for (const d of box.children) d.style.opacity = '0'; }, 3000); }
        })()
        """;
}
