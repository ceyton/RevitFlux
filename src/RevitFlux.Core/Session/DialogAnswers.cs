using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitFlux.Core.Session;

/// <summary>
/// Answers the model declares ahead of a call for Revit dialogs it expects ("delete the
/// constraints?" and the like). They apply only while a RevitFlux call runs, until they
/// expire, and every use is reported in the call's reply.
/// </summary>
public sealed class DialogAnswers
{
    /// <summary>Answer names and the result codes Revit dialogs use.</summary>
    public static readonly IReadOnlyDictionary<string, int> Codes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["ok"] = 1, ["cancel"] = 2, ["retry"] = 4, ["yes"] = 6, ["no"] = 7, ["close"] = 8,
        ["link1"] = 1001, ["link2"] = 1002, ["link3"] = 1003, ["link4"] = 1004
    };

    public const int MaxMinutes = 60;

    private readonly object _lock = new object();
    private List<Rule> _rules = new List<Rule>();

    public sealed class Rule
    {
        public Rule(string match, string answer, DateTime expiresUtc)
        {
            Match = match;
            Answer = answer;
            ExpiresUtc = expiresUtc;
        }

        public string Match { get; }
        public string Answer { get; }
        public DateTime ExpiresUtc { get; }
    }

    /// <summary>Replaces the rules. Returns an error for an empty match or unknown answer.</summary>
    public string? Set(IEnumerable<(string match, string answer)> rules, double minutes, DateTime nowUtc)
    {
        var list = new List<Rule>();
        var expires = nowUtc.AddMinutes(Math.Max(1, Math.Min(minutes, MaxMinutes)));
        foreach (var (match, answer) in rules)
        {
            if (string.IsNullOrWhiteSpace(match)) return "Each answer needs a match (dialog id or part of its text).";
            if (!Codes.ContainsKey(answer ?? "")) return $"Unknown answer '{answer}'. Use {string.Join(", ", Codes.Keys)}.";
            list.Add(new Rule(match.Trim(), answer!.ToLowerInvariant(), expires));
        }
        lock (_lock) _rules = list;
        return null;
    }

    public void Clear()
    {
        lock (_lock) _rules = new List<Rule>();
    }

    public IReadOnlyList<Rule> Active(DateTime nowUtc)
    {
        lock (_lock) return _rules.Where(r => r.ExpiresUtc > nowUtc).ToList();
    }

    /// <summary>The first live rule whose match equals the dialog id or occurs in its text.</summary>
    public bool TryAnswer(string? dialogId, string? message, DateTime nowUtc, out int code, out string answer)
    {
        code = 0;
        answer = "";
        foreach (var rule in Active(nowUtc))
        {
            var hit = string.Equals(rule.Match, dialogId, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(message) && message!.IndexOf(rule.Match, StringComparison.OrdinalIgnoreCase) >= 0);
            if (!hit) continue;
            code = Codes[rule.Answer];
            answer = rule.Answer;
            return true;
        }
        return false;
    }
}
