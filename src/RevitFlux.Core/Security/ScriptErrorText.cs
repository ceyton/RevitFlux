using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RevitFlux.Core.Security;

/// <summary>
/// Describes a script's runtime error so the caller can fix it without guessing: the script
/// line, the statement on it, the call that failed, the message and the errors behind it.
/// </summary>
public static class ScriptErrorText
{
    private const int MaxStatement = 160;

    /// <param name="where">"Line 4" for a script file and line, null for any other file.</param>
    /// <param name="source">The compiled text of a script file, null for any other file.</param>
    public static string Describe(Exception ex, Func<string, int, string?> where, Func<string, string?> source)
    {
        var frames = Frames(ex);
        var at = frames.FindIndex(f => f.File != null && f.Line > 0 && where(f.File, f.Line) != null);

        var sb = new StringBuilder(ex.GetType().Name);
        if (at >= 0)
        {
            var frame = frames[at];
            sb.Append(" at ").Append(where(frame.File!, frame.Line));
            var statement = Statement(source(frame.File!), frame.Line, frame.Column);
            if (statement.Length > 0) sb.Append(" `").Append(statement).Append('`');
            if (at > 0 && frames[at - 1].Method.Length > 0) sb.Append(" in ").Append(frames[at - 1].Method);
        }
        sb.Append(": ").Append(Message(ex));

        var depth = 0;
        for (var inner = ex.InnerException; inner != null && depth < 3; inner = inner.InnerException, depth++)
            sb.Append(" | Caused by ").Append(inner.GetType().Name).Append(": ").Append(Message(inner));

        if (at < 0)
        {
            // No line info: show the top frames instead of the whole trace.
            var top = (ex.StackTrace ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(3).ToList();
            if (top.Count > 0) sb.Append(" | ").Append(string.Join(" | ", top));
        }
        return sb.ToString();
    }

    /// <summary>The statement that starts at a line and column (1-based), on one line and shortened.</summary>
    public static string Statement(string? code, int line, int column)
    {
        if (string.IsNullOrEmpty(code) || line < 1) return "";
        var lines = code!.Replace("\r\n", "\n").Split('\n');
        if (line > lines.Length) return "";
        // A column outside the line means the position is not exact: show the line from its start.
        var start = column >= 1 && column <= lines[line - 1].Length ? column - 1 : 0;
        var text = string.Join("\n", lines.Skip(line - 1)).Substring(start);

        var end = text.Length;
        var depth = 0;
        for (var i = 0; i < text.Length && i < 2000; i++)
        {
            var c = text[i];
            if (c == '"' || c == '\'')
            {
                for (i++; i < text.Length && text[i] != c && text[i] != '\n'; i++)
                    if (text[i] == '\\') i++;
            }
            else if (c == '(' || c == '[') depth++;
            else if (c == ')' || c == ']') depth--;
            else if (depth <= 0 && (c == ';' || c == '{' || c == '}'))
            {
                end = i;
                break;
            }
        }
        var one = Regex.Replace(WithoutTracker(text.Substring(0, Math.Min(end, text.Length))), @"\s+", " ").Trim();
        return one.Length <= MaxStatement ? one : one.Substring(0, MaxStatement) + "...";
    }

    /// <summary>Takes out the calls <see cref="ScriptRewriter.TrackScopes"/> put in, so the caller sees their own code.</summary>
    private static string WithoutTracker(string text)
    {
        const string call = ScriptRewriter.TrackerName + ".Track(";
        int at;
        while ((at = text.IndexOf(call, StringComparison.Ordinal)) >= 0)
        {
            var depth = 1;
            var i = at + call.Length;
            for (; i < text.Length && depth > 0; i++)
                depth += text[i] == '(' ? 1 : text[i] == ')' ? -1 : 0;
            if (depth == 0) text = text.Remove(i - 1, 1);
            text = text.Remove(at, call.Length);
        }
        return text;
    }

    private static string Message(Exception ex)
    {
        var text = (ex.Message ?? "").Trim();
        return text.Length == 0 ? "(Revit gave no message)" : text;
    }

    private sealed class Frame
    {
        public string? File;
        public int Line;
        public int Column;
        public string Method = "";
    }

    private static List<Frame> Frames(Exception ex)
    {
        var result = new List<Frame>();
        try
        {
            foreach (var frame in new StackTrace(ex, true).GetFrames() ?? new StackFrame[0])
            {
                var method = frame.GetMethod();
                result.Add(new Frame
                {
                    File = frame.GetFileName(),
                    Line = frame.GetFileLineNumber(),
                    Column = frame.GetFileColumnNumber(),
                    Method = method == null ? "" : (method.DeclaringType?.Name ?? "") + "." + method.Name
                });
            }
        }
        catch { /* the message alone is still an answer */ }
        return result;
    }
}
