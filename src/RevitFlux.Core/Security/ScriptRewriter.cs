using System.Collections.Generic;
using System.Text.RegularExpressions;
using RevitFlux.Core.Tools;

namespace RevitFlux.Core.Security;

/// <summary>
/// Source rewrites applied to send_code_to_revit scripts after the sandbox check.
/// Every Transaction, SubTransaction, TransactionGroup and edit scope a script creates is
/// registered with the runner, so the runner can close whatever the script leaves open
/// (a leaked open transaction crashes Revit on the next script).
/// </summary>
public static class ScriptRewriter
{
    public const string TrackerName = "__scopes";

    private static readonly Regex ScopeCreation = new Regex(
        @"\bnew\s+(?:global::)?(?:Autodesk\.Revit\.DB\.(?:Architecture\.)?)?(Transaction|SubTransaction|TransactionGroup|SketchEditScope|StairsEditScope)\s*\(",
        RegexOptions.Compiled);

    private static readonly Regex OwnTransaction = new Regex(
        @"\bnew\s+(?:Autodesk\.Revit\.DB\.)?(Transaction|TransactionGroup)\s*\(", RegexOptions.Compiled);

    private static readonly Regex EditScope = new Regex(
        @"\bnew\s+(?:Autodesk\.Revit\.DB\.(?:Architecture\.)?)?(SketchEditScope|StairsEditScope)\s*\(", RegexOptions.Compiled);

    /// <summary>Wraps each scope creation as <c>__scopes.Track(new X(...))</c>. Lines are kept.</summary>
    public static string TrackScopes(string code)
    {
        if (string.IsNullOrEmpty(code)) return code;
        var cleaned = CodeSandboxV2.StripCommentsAndStrings(code);
        var inserts = new List<KeyValuePair<int, string>>();
        foreach (Match m in ScopeCreation.Matches(cleaned))
        {
            var open = m.Index + m.Length - 1;
            var close = MatchingParen(cleaned, open);
            if (close < 0) continue; // let the compiler report it
            inserts.Add(new KeyValuePair<int, string>(m.Index, TrackerName + ".Track("));
            inserts.Add(new KeyValuePair<int, string>(close + 1, ")"));
        }
        if (inserts.Count == 0) return code;

        // Apply from the end so earlier positions stay valid. Equal positions cannot occur:
        // a creation starts with "new", never right after a closing parenthesis.
        inserts.Sort((a, b) => b.Key.CompareTo(a.Key));
        var sb = new System.Text.StringBuilder(code);
        foreach (var ins in inserts) sb.Insert(ins.Key, ins.Value);
        return sb.ToString();
    }

    /// <summary>
    /// "auto" opens a transaction around the script. A script that opens its own transaction
    /// would fail inside it ("Starting a new transaction is not permitted"), and an edit scope
    /// cannot start inside a transaction or group, so auto picks the mode that works.
    /// </summary>
    public static ScriptTransactionMode ResolveAuto(ScriptTransactionMode requested, string code, out string? note)
    {
        note = null;
        if (requested != ScriptTransactionMode.Auto || string.IsNullOrEmpty(code)) return requested;
        var cleaned = CodeSandboxV2.StripCommentsAndStrings(code);
        if (EditScope.IsMatch(cleaned))
        {
            note = "manual (script opens an edit scope)";
            return ScriptTransactionMode.Manual;
        }
        if (OwnTransaction.IsMatch(cleaned))
        {
            note = "group (script opens its own transactions)";
            return ScriptTransactionMode.Group;
        }
        return requested;
    }

    /// <summary>True when the script opens its own Transaction or TransactionGroup.</summary>
    public static bool OpensOwnTransaction(string code) =>
        !string.IsNullOrEmpty(code) && OwnTransaction.IsMatch(CodeSandboxV2.StripCommentsAndStrings(code));

    private static int MatchingParen(string s, int open)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            if (s[i] == '(') depth++;
            else if (s[i] == ')' && --depth == 0) return i;
        }
        return -1;
    }
}
