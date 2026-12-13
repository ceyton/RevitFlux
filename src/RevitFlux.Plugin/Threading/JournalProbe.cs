using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace RevitFlux.Plugin.Threading;

/// <summary>
/// Reads the end of Revit's journal to name a task dialog that is still open, so a "Revit did
/// not become available" error can say what blocks it. Revit writes
/// <c>' 0:&lt; TaskDialog "text"</c> when a dialog opens and <c>"TaskDialogResult" , "text"</c>
/// when it is answered.
/// </summary>
public static class JournalProbe
{
    private static readonly Regex Opened = new Regex(@"TaskDialog\s+""(?<t>[^""]+)""", RegexOptions.Compiled);
    private static readonly Regex Answered = new Regex(@"""TaskDialogResult""\s*,\s*""(?<t>[^""]+)""", RegexOptions.Compiled);

    /// <summary>The text of an unanswered task dialog, or null.</summary>
    public static string? OpenDialog(string? journalPath)
    {
        try
        {
            if (string.IsNullOrEmpty(journalPath) || !File.Exists(journalPath)) return null;
            return OpenDialogIn(ReadTail(journalPath!, 64 * 1024));
        }
        catch
        {
            return null;
        }
    }

    public static string? OpenDialogIn(string tail)
    {
        string? open = null;
        foreach (var line in tail.Split('\n'))
        {
            var a = Answered.Match(line);
            if (a.Success)
            {
                if (open != null && a.Groups["t"].Value == open) open = null;
                continue;
            }
            var o = Opened.Match(line);
            if (o.Success) open = o.Groups["t"].Value;
        }
        if (open == null) return null;
        return open.Length > 120 ? open.Substring(0, 120) + "..." : open;
    }

    private static string ReadTail(string path, int bytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var start = Math.Max(0, fs.Length - bytes);
        fs.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[fs.Length - start];
        var read = fs.Read(buffer, 0, buffer.Length);
        return Encoding.UTF8.GetString(buffer, 0, read);
    }
}
