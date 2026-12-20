using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tasks;
using Xunit;

namespace RevitFlux.Tests.Tasks;

/// <summary>Milestone 2: the user grants a delegation in Revit; the assistant can only ask and stop.</summary>
public class DelegationActionsTests
{
    private static CortexSession Session(Func<string, int, string?, bool?>? critical, string? doc = "doc-A", long? view = 7)
    {
        var s = new CortexSession(new SessionStore()) { InstanceId = "r1", CriticalConfirmAction = critical, ModelIdentity = "unsaved:Project1", ActiveViewId = view };
        if (doc != null) s.DocumentToken = doc;
        return s;
    }

    private static JObject Request(int? minutes = null, object? ops = null) => new JObject
    {
        ["action"] = "request",
        ["operations"] = ops == null ? new JArray("tag_elements") : JToken.FromObject(ops),
        ["minutes"] = minutes ?? 30,
        ["reason"] = "tag the other 40 doors on level 1"
    };

    private static JObject Data(CortexResult<object> r)
    {
        Assert.True(r.Success, r.Error?.Message);
        return JObject.FromObject(r.Data!);
    }

    [Fact]
    public void Request_AsksTheUser_InADialogAutoModeDoesNotAnswer_ThenGrants()
    {
        string? asked = null; string? text = null; var count = 0;
        var s = Session((a, n, d) => { asked = a; count = n; text = d; return true; });
        s.AutoMode = true;
        var d = Data(DelegationActions.Execute(Request(), s));
        Assert.NotNull(asked); // asked although Auto mode is on
        Assert.Equal(200, count);
        Assert.Contains("\"Project1\", in the active view only", text);
        Assert.Contains("tag the other 40 doors", text);
        Assert.Contains("Stop", text);
        Assert.Equal(AuthorityMode.Delegated, s.Authority.Mode);
        Assert.Equal("one view", d["where"]!.ToString());
        Assert.Equal(0, d["elementsUsed"]!.Value<int>());
    }

    [Fact]
    public void Request_Declined_OrNoDialog_GrantsNothing()
    {
        var declined = Session((_, _, _) => false);
        Assert.Equal(CortexErrorCode.Cancelled, DelegationActions.Execute(Request(), declined).Error!.Code);
        Assert.Equal(AuthorityMode.Review, declined.Authority.Mode);
        var nobody = Session(null);
        Assert.False(DelegationActions.Execute(Request(), nobody).Success);
        Assert.Empty(nobody.Authority.Active());
    }

    [Fact]
    public void Request_AnswerGivenAfterTheModelSwitched_IsIgnored()
    {
        CortexSession? s = null;
        s = Session((_, _, _) => { s!.DocumentToken = "doc-B"; return true; });
        Assert.False(DelegationActions.Execute(Request(), s).Success);
        Assert.Empty(s.Authority.Active());
    }

    [Theory]
    [InlineData("delete_element", "Cannot be delegated: delete_element")]
    [InlineData("", "Name the operations")]
    public void Request_OnlyDelegableOperations(string op, string message)
    {
        var asked = false;
        var s = Session((_, _, _) => asked = true);
        var r = DelegationActions.Execute(Request(ops: op.Length == 0 ? Array.Empty<string>() : new[] { op }), s);
        Assert.False(r.Success);
        Assert.Contains(message, r.Error!.Message);
        Assert.False(asked);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(121)]
    public void Request_AtMostTwoHours(int minutes)
    {
        var r = DelegationActions.Execute(Request(minutes), Session((_, _, _) => true));
        Assert.Contains("minutes: 1 to 120", r.Error!.Message);
    }

    [Fact]
    public void Request_RefusedInInspectMode_AndWithoutAModelOrView()
    {
        var inspect = Session((_, _, _) => true);
        inspect.Authority.Mode = AuthorityMode.Inspect;
        Assert.Equal(CortexErrorCode.PermissionDenied, DelegationActions.Execute(Request(), inspect).Error!.Code);
        Assert.Contains("Open a model", DelegationActions.Execute(Request(), Session((_, _, _) => true, doc: null)).Error!.Message);
        Assert.Contains("No active view", DelegationActions.Execute(Request(), Session((_, _, _) => true, view: null)).Error!.Message);
    }

    [Fact]
    public void Stop_NeverAsks_AndReturnsToReview()
    {
        var s = Session((_, _, _) => true);
        var id = Data(DelegationActions.Execute(Request(), s))["id"]!.ToString();
        s.CriticalConfirmAction = (_, _, _) => throw new InvalidOperationException("stop must not ask");
        var d = Data(DelegationActions.Execute(new JObject { ["action"] = "stop", ["id"] = id }, s));
        Assert.Equal(1, d["stopped"]!.Value<int>());
        Assert.Equal("review", d["mode"]!.ToString());
        Assert.False(DelegationActions.Execute(new JObject { ["action"] = "stop", ["id"] = id }, s).Success);
        var status = Data(DelegationActions.Execute(new JObject(), s));
        Assert.Empty((JArray)status["active"]!);
        Assert.Equal("stopped by the assistant", status["lastEnded"]!["because"]!.ToString());
    }

    [Fact]
    public void Banner_ShowsUseAndEnd_AndDisappearsWhenStopped()
    {
        var s = Session((_, _, _) => true);
        Assert.Null(DelegationActions.Banner(s.Authority));
        Data(DelegationActions.Execute(Request(), s));
        var change = new ChangeRequest { Operation = "tag_elements", Scope = s.CurrentScope()!, Elements = 12 };
        Assert.Equal(AuthorityVerdict.Allowed, s.Authority.Decide(change, s.CurrentScope()).Verdict);
        var banner = DelegationActions.Banner(s.Authority)!.Value;
        Assert.Equal("Allowed without asking: tags like the example", banner.Title);
        Assert.StartsWith("12 of 200 elements · one view · until ", banner.Detail);
        s.Authority.RevokeAll("stopped from the status panel");
        Assert.Null(DelegationActions.Banner(s.Authority));
    }

    [Fact]
    public void Changed_IsRaised_OnGrantUseAndEnd()
    {
        var s = Session((_, _, _) => true);
        var raised = 0;
        s.Authority.Changed += () => raised++;
        Data(DelegationActions.Execute(Request(), s));
        Assert.Equal(1, raised);
        s.Authority.Decide(new ChangeRequest { Operation = "tag_elements", Scope = s.CurrentScope()!, Elements = 3 }, s.CurrentScope());
        Assert.Equal(2, raised);
        s.Authority.ScopeChanged(null);
        Assert.Equal(3, raised);
        Assert.Equal(AuthorityMode.Review, s.Authority.Mode);
    }

    [Fact]
    public void NewWarnings_AfterADelegatedChange_EndTheDelegation()
    {
        var s = Session((_, _, _) => true);
        Data(DelegationActions.Execute(Request(), s));
        var decision = s.Authority.Decide(new ChangeRequest { Operation = "tag_elements", Scope = s.CurrentScope()!, Elements = 3 }, s.CurrentScope());
        Assert.NotNull(decision.PolicyId);
        Assert.False(s.Authority.NoteWarnings(decision.PolicyId, 0));
        Assert.True(s.Authority.NoteWarnings(decision.PolicyId, 1));
        Assert.Empty(s.Authority.Active());
        Assert.Equal("1 new warning(s)", s.Authority.LastEnded()!.RevokedBecause);
        Assert.Equal(AuthorityVerdict.NeedsReview,
            s.Authority.Decide(new ChangeRequest { Operation = "tag_elements", Scope = s.CurrentScope()!, Elements = 1 }, s.CurrentScope()).Verdict);
    }

    [Fact]
    public void ExpiredDelegation_EndsOnItsOwn()
    {
        var now = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
        var authority = new Authority(() => now);
        var scope = new ScopeToken("r1", 1, "doc-A", "x", 0, 7);
        authority.Delegate(new[] { "tag_elements" }, scope, TimeSpan.FromMinutes(5));
        Assert.Single(authority.Active());
        now = now.AddMinutes(6);
        Assert.Empty(authority.Active());
        Assert.Equal("time is up", authority.LastEnded()!.RevokedBecause);
        Assert.Equal(AuthorityMode.Review, authority.Mode);
    }

    [Theory]
    [InlineData("unsaved:Project1", "Project1")]
    [InlineData("unsaved:Project1#doc-3-ab12cd34", "Project1")]
    [InlineData(@"path:c:\jobs\tower a.rvt", "tower a")]
    [InlineData("central:7f3c0b5e-1111-2222-3333-444455556666", null)]
    [InlineData("", null)]
    public void ModelName_IsReadable(string identity, string? expected) =>
        Assert.Equal(expected, DelegationActions.ModelName(identity));
}
