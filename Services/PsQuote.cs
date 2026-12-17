namespace Boo.Services;

/// <summary>
/// Text inside PowerShell single quotes ('...'). PowerShell also treats typographic quotes as single quotes
/// (‘ ’ ‚ ‛): if only «'» is doubled, a folder called «x’;calc;’» escapes the string and runs what follows.
/// All of them are doubled, as PowerShell itself does (EscapeSingleQuotedStringContent).
/// </summary>
public static class PsQuote
{
    public static string Escape(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            sb.Append(c);
            if (c is '\'' or '‘' or '’' or '‚' or '‛') sb.Append(c);
        }
        return sb.ToString();
    }
}
