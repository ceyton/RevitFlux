using RevitFlux.Core.Security;
using Xunit;

namespace RevitFlux.Tests.Security;

public class SessionKeyTests
{
    [Fact]
    public void Create_WritesANewRandomKey()
    {
        var path = Path.Combine(Path.GetTempPath(), "rf-key-" + Guid.NewGuid().ToString("N"), SessionKey.FileName);
        var first = SessionKey.Create(path);
        Assert.Equal(64, first.Length);
        Assert.Equal(first, File.ReadAllText(path));
        Assert.NotEqual(first, SessionKey.Create(path));
    }

    [Theory]
    [InlineData("abc", "abc", true)]
    [InlineData("abc", "abd", false)]
    [InlineData("abc", "ab", false)]
    [InlineData("abc", null, false)]
    public void Matches_ComparesWholeKeys(string expected, string? given, bool match) =>
        Assert.Equal(match, SessionKey.Matches(expected, given));
}
