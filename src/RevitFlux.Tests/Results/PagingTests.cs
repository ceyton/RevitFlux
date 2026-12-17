using System;
using System.Linq;
using RevitFlux.Core.Results;
using Xunit;

namespace RevitFlux.Tests.Results;

/// <summary>Milestone 1 regression: counters stay true when a list is cut into pages.</summary>
public class PagingTests
{
    [Fact]
    public void FiveHundredThirtySeven_Matches_With500Limit()
    {
        var ids = Enumerable.Range(1, 537).Select(i => (long)i * 7).ToList();
        var shuffled = ids.OrderBy(i => (i * 7919) % 541).ToList();

        var first = Paging.Cut(shuffled, i => i, 0, 500);
        Assert.Equal(537, first.Matched);
        Assert.Equal(500, first.Returned);
        Assert.Equal(37, first.Remaining);
        Assert.Equal(500, first.NextOffset);
        Assert.True(first.Truncated);

        var second = Paging.Cut(shuffled, i => i, first.NextOffset!.Value, 500);
        Assert.Equal(37, second.Returned);
        Assert.Equal(0, second.Remaining);
        Assert.Null(second.NextOffset);

        // Together the pages are the whole set, once each, in a stable order.
        Assert.Equal(ids, first.Items.Concat(second.Items).ToList());
        Assert.Equal(first.Digest, second.Digest);
    }

    [Fact]
    public void Digest_IsTheSameInAnyOrder_AndChangesWithTheSet()
    {
        var a = Paging.DigestOf(new long[] { 3, 1, 2 });
        Assert.Equal(a, Paging.DigestOf(new long[] { 1, 2, 3 }));
        Assert.NotEqual(a, Paging.DigestOf(new long[] { 1, 2 }));
    }

    [Fact]
    public void LimitAndOffset_AreClamped()
    {
        var p = Paging.Cut(Enumerable.Range(1, 3).Select(i => (long)i), i => i, offset: 10, limit: 0);
        Assert.Equal(3, p.Matched);
        Assert.Equal(0, p.Returned);
        Assert.Equal(0, p.Remaining);
        Assert.Throws<ArgumentNullException>(() => Paging.Cut<long>(null!, i => i));
    }

    [Fact]
    public void SmallList_IsNotTruncated()
    {
        var p = Paging.Cut(new long[] { 5, 4 }, i => i);
        Assert.False(p.Truncated);
        Assert.Equal(new long[] { 4, 5 }, p.Items);
    }
}
