using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace RevitFlux.Core.Results;

/// <summary>
/// One page of a complete, deterministic match list. Counters stay true: matched is every
/// match, returned is this page, remaining is what comes after it. The digest identifies the
/// whole match set, so an edit "of all of them" can prove it saw the same complete set.
/// </summary>
public sealed class Page<T>
{
    public int Matched { get; }
    public int Offset { get; }
    public IReadOnlyList<T> Items { get; }
    public int Returned => Items.Count;
    public int Remaining => Math.Max(0, Matched - Offset - Returned);
    public bool Truncated => Remaining > 0 || Offset > 0;
    /// <summary>Offset of the next page, or null when this is the last.</summary>
    public int? NextOffset => Remaining > 0 ? Offset + Returned : (int?)null;
    public string Digest { get; }

    internal Page(int matched, int offset, IReadOnlyList<T> items, string digest)
    {
        Matched = matched;
        Offset = offset;
        Items = items;
        Digest = digest;
    }
}

public static class Paging
{
    public const int DefaultLimit = 500;
    public const int MaxLimit = 5000;

    /// <summary>
    /// Sorts matches by <paramref name="key"/> (stable across calls on an unchanged model) and
    /// cuts one page. Limit is clamped to 1..<see cref="MaxLimit"/>; offset to 0..matched.
    /// </summary>
    public static Page<T> Cut<T>(IEnumerable<T> matches, Func<T, long> key, int offset = 0, int limit = DefaultLimit)
    {
        var all = matches.OrderBy(key).ToList();
        limit = Math.Max(1, Math.Min(MaxLimit, limit));
        offset = Math.Max(0, Math.Min(all.Count, offset));
        var items = all.Skip(offset).Take(limit).ToList();
        return new Page<T>(all.Count, offset, items, DigestOf(all.Select(key)));
    }

    /// <summary>A short, order-independent fingerprint of a set of ids.</summary>
    public static string DigestOf(IEnumerable<long> ids)
    {
        var text = string.Join(",", ids.Distinct().OrderBy(i => i));
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
        return string.Concat(hash.Take(8).Select(b => b.ToString("x2")));
    }
}
