using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace Boo.Services;

/// <summary>
/// BooSight's Start menu shortcut, with the ghost and the app identity (AppUserModelID).
/// On Windows 11 the taskbar takes the icon from that shortcut; without it, it showed the generic icon.
/// It also makes BooSight appear in Start and pinnable. Created at startup and fixed if BooSight.exe moves.
/// </summary>
public static class StartMenuShortcut
{
    private static string LinkPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "BooSight.lnk");

    /// <summary>The shortcuts from when the app was called Boo (Start menu and desktop).</summary>
    private static readonly string[] OldLinks =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Boo.lnk"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Boo.lnk"),
    ];

    /// <summary>Removes the «Boo» shortcuts pointing to this install (the desktop one is recreated with the new name).</summary>
    private static void RemoveOldLinks(string exe)
    {
        var home = Path.GetDirectoryName(Path.GetDirectoryName(exe)) ?? ""; // …\BooApp (current\BooSight.exe)
        foreach (var old in OldLinks)
        {
            try
            {
                if (!File.Exists(old)) continue;
                var link = (IShellLinkW)new CShellLink();
                ((IPersistFile)link).Load(old, 0);
                var target = new StringBuilder(260);
                link.GetPath(target, target.Capacity, IntPtr.Zero, 0);
                var t = target.ToString();
                if (!t.EndsWith("BooSight.exe", StringComparison.OrdinalIgnoreCase) && !t.StartsWith(home, StringComparison.OrdinalIgnoreCase)) continue;
                bool desktop = old.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), StringComparison.OrdinalIgnoreCase);
                File.Delete(old);
                if (desktop) Save(Path.Combine(Path.GetDirectoryName(old)!, "BooSight.lnk"), exe, null);
            }
            catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidCastException) { }
        }
    }

    /// <summary>Already created (the usual case after the first time).</summary>
    public static bool Exists => File.Exists(LinkPath);

    public static void Ensure(string appUserModelId)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is null) return;
            RemoveOldLinks(exe);

            if (File.Exists(LinkPath))
            {
                // Read in a separate one: opened read-only, Windows then doesn't let changes be saved (STG_E_ACCESSDENIED).
                var existing = (IShellLinkW)new CShellLink();
                ((IPersistFile)existing).Load(LinkPath, 0);
                var current = new StringBuilder(260);
                existing.GetPath(current, current.Capacity, IntPtr.Zero, 0);
                if (string.Equals(current.ToString(), exe, StringComparison.OrdinalIgnoreCase) && HasAppId(existing, appUserModelId)) return;
            }

            // BooSight has moved (or had no shortcut): write a new one.
            Save(LinkPath, exe, appUserModelId);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidCastException)
        {
            BooLog.Error("Start menu shortcut", ex); // without it, BooSight works the same (only the taskbar icon)
        }
    }

    /// <summary>Writes a shortcut to <paramref name="exe"/>, with the app identity if given.</summary>
    private static void Save(string path, string exe, string? appUserModelId)
    {
        var link = (IShellLinkW)new CShellLink();
        link.SetPath(exe);
        link.SetWorkingDirectory(Path.GetDirectoryName(exe)!);
        link.SetIconLocation(exe, 0);
        link.SetDescription(Loc.T("BooSight: why your AI does what it does"));

        if (appUserModelId is not null)
        {
            var store = (IPropertyStore)link;
            var key = AppUserModelIdKey;
            var value = PropVariant.FromString(appUserModelId);
            try
            {
                store.SetValue(ref key, ref value);
                store.Commit();
            }
            finally { value.Clear(); }
        }

        ((IPersistFile)link).Save(path, true);
    }

    /// <summary>
    /// When uninstalling BooSight: removes the Start menu shortcut (BooSight recreates it at startup) and the desktop one
    /// (created by the setup wizard, which has no uninstaller of its own).
    /// </summary>
    public static void Remove()
    {
        var desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "BooSight.lnk");
        foreach (var link in new[] { LinkPath, desktop }.Concat(OldLinks))
        {
            try { if (File.Exists(link)) File.Delete(link); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* se queda: no impide desinstalar */ }
        }
    }

    private static bool HasAppId(IShellLinkW link, string appUserModelId)
    {
        var key = AppUserModelIdKey;
        ((IPropertyStore)link).GetValue(ref key, out var value);
        try { return value.vt == 31 && Marshal.PtrToStringUni(value.pointer) == appUserModelId; }
        finally { value.Clear(); }
    }

    // ───── Windows shell interop ─────

    private static PropertyKey AppUserModelIdKey => new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey(Guid fmtid, uint pid)
    {
        public Guid fmtid = fmtid;
        public uint pid = pid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr pointer;

        public static PropVariant FromString(string s) => new() { vt = 31 /* VT_LPWSTR */, pointer = Marshal.StringToCoTaskMemUni(s) };

        public void Clear() => PropVariantClear(ref this);

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropVariant pvar);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class CShellLink;

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    private interface IPropertyStore
    {
        void GetCount(out uint cProps);
        void GetAt(uint iProp, out PropertyKey pkey);
        void GetValue(ref PropertyKey key, out PropVariant pv);
        void SetValue(ref PropertyKey key, ref PropVariant pv);
        void Commit();
    }
}
