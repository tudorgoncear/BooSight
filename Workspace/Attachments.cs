using System.IO;
using System.Windows.Media.Imaging;

namespace Boo.Workspace;

/// <summary>
/// Images attached to the chat. Copied to %LocalAppData%\BooSight\attachments\ so the history keeps
/// showing them even if the original is moved or deleted, and to give agents a specific folder to look in.
/// </summary>
public static class Attachments
{
    public static readonly string Dir = global::Boo.Services.AppPaths.In("attachments");

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp" };

    public const long MaxBytes = 20 * 1024 * 1024;

    public static bool IsImage(string path) => ImageExtensions.Contains(Path.GetExtension(path));

    /// <summary>Copies an image to the attachments folder and returns the copy's path.</summary>
    public static string Import(string path)
    {
        Directory.CreateDirectory(Dir);
        var info = new FileInfo(path);
        if (info.Length > MaxBytes) throw new InvalidOperationException(Loc.F("{0} is larger than 20 MB.", info.Name));
        var target = Path.Combine(Dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..24] + info.Extension.ToLowerInvariant());
        File.Copy(path, target);
        return target;
    }

    /// <summary>Saves an image pasted from the clipboard as PNG (for example, a screenshot with Win+Shift+S).</summary>
    public static string SaveClipboardImage(BitmapSource image)
    {
        Directory.CreateDirectory(Dir);
        var target = Path.Combine(Dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-captura-{Guid.NewGuid():N}"[..32] + ".png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var fs = File.Create(target);
        encoder.Save(fs);
        return target;
    }

    public static string MimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        _ => "image/png",
    };

    public static string ToDataUri(string path) => $"data:{MimeType(path)};base64,{Convert.ToBase64String(File.ReadAllBytes(path))}";

    /// <summary>Text for agents that read files on their own (Claude Code, terminal agents).</summary>
    public static string PromptNote(IReadOnlyList<string> images) =>
        Loc.T("\n\nI've attached ") + (images.Count == 1 ? Loc.T("this image") : Loc.F("these {0} images", images.Count)) +
        Loc.T("; open it") + (images.Count == 1 ? "" : "s") + Loc.T(" and look at") + (images.Count == 1 ? "la" : "las") + Loc.T(" before answering:\n") +
        string.Join("\n", images.Select(p => "- " + p));
}
