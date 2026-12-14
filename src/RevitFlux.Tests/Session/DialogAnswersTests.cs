using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Session;
using Xunit;

namespace RevitFlux.Tests.Session;

public class DialogAnswersTests
{
    private static readonly DateTime Now = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Answer_MatchesDialogId_OrPartOfTheText()
    {
        var d = new DialogAnswers();
        Assert.Null(d.Set(new[] { ("TaskDialog_Delete_Constraints", "yes"), ("will be deleted", "ok") }, 10, Now));

        Assert.True(d.TryAnswer("TaskDialog_Delete_Constraints", "", Now, out var code, out var answer));
        Assert.Equal(6, code);
        Assert.Equal("yes", answer);

        Assert.True(d.TryAnswer("Other", "3 elements WILL BE DELETED.", Now, out code, out _));
        Assert.Equal(1, code);

        Assert.False(d.TryAnswer("Unrelated", "Something else", Now, out _, out _));
    }

    [Fact]
    public void Answers_Expire()
    {
        var d = new DialogAnswers();
        d.Set(new[] { ("x", "cancel") }, 5, Now);
        Assert.True(d.TryAnswer("x", null, Now.AddMinutes(4), out _, out _));
        Assert.False(d.TryAnswer("x", null, Now.AddMinutes(6), out _, out _));
        Assert.Empty(d.Active(Now.AddMinutes(6)));
    }

    [Fact]
    public void Minutes_AreCappedAtAnHour()
    {
        var d = new DialogAnswers();
        d.Set(new[] { ("x", "ok") }, 600, Now);
        Assert.Equal(Now.AddMinutes(DialogAnswers.MaxMinutes), d.Active(Now).Single().ExpiresUtc);
    }

    [Fact]
    public void UnknownAnswer_OrEmptyMatch_IsRefused_AndKeepsTheOldRules()
    {
        var d = new DialogAnswers();
        d.Set(new[] { ("keep", "ok") }, 10, Now);
        Assert.Contains("Unknown answer", d.Set(new[] { ("x", "maybe") }, 10, Now));
        Assert.Contains("match", d.Set(new[] { (" ", "ok") }, 10, Now));
        Assert.Equal("keep", d.Active(Now).Single().Match);
    }

    [Fact]
    public void Report_ListsDialogs_WhoAnswered_AndCountsTheRest()
    {
        var r = new CallReport();
        r.AddDialog("A", "First", "yes");
        r.AddDialog("B", new string('x', 300), null);
        for (var i = 0; i < 6; i++) r.AddDialog("C", null, "ok");
        var o = new JObject();
        r.WriteTo(o);

        var dialogs = (JArray)o["dialogs"]!;
        Assert.Equal(5, dialogs.Count);
        Assert.Equal("yes", dialogs[0]["answer"]!.Value<string>());
        Assert.Equal("user", dialogs[1]["answer"]!.Value<string>());
        Assert.True(dialogs[1]["text"]!.Value<string>()!.Length <= 203);
        Assert.Equal(3, o["dialogsOmitted"]!.Value<int>());
        Assert.False(r.IsEmpty);
    }
}
