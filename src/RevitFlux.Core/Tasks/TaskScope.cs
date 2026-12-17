using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace RevitFlux.Core.Tasks;

/// <summary>What a plan or call depends on; a change to any of these invalidates it.</summary>
[Flags]
public enum ScopeDependency
{
    None = 0,
    /// <summary>The open document (always implied for model work).</summary>
    Document = 1,
    /// <summary>Any model change since the plan was made.</summary>
    Revision = 2,
    View = 4,
    Selection = 8,
    Links = 16,
    Phase = 32,
    Standard = 64,
}

/// <summary>
/// An immutable snapshot of where a task runs: which Revit, which connection, which open
/// document (a token issued when it was opened, not its path or title), its revision, view,
/// phase, selection and link placement. Bound when a request is made; compared again on the
/// Revit thread and right before a write. Any relevant difference stops the write.
/// </summary>
public sealed class ScopeToken
{
    public string InstanceId { get; }
    public long ConnectionGeneration { get; }
    public string DocumentToken { get; }
    /// <summary>Durable model identity where known (central GUID, path); informational.</summary>
    public string ModelIdentity { get; }
    public long Revision { get; }
    public long? ViewId { get; }
    public long? PhaseId { get; }
    public string? SelectionDigest { get; }
    public string? LinksDigest { get; }
    public string? StandardVersion { get; }

    public ScopeToken(string instanceId, long connectionGeneration, string documentToken, string modelIdentity,
        long revision, long? viewId = null, long? phaseId = null, string? selectionDigest = null,
        string? linksDigest = null, string? standardVersion = null)
    {
        InstanceId = instanceId;
        ConnectionGeneration = connectionGeneration;
        DocumentToken = documentToken;
        ModelIdentity = modelIdentity;
        Revision = revision;
        ViewId = viewId;
        PhaseId = phaseId;
        SelectionDigest = selectionDigest;
        LinksDigest = linksDigest;
        StandardVersion = standardVersion;
    }

    /// <summary>
    /// Why <paramref name="now"/> no longer matches this scope for something that depends on
    /// <paramref name="on"/>. Empty means still valid. Instance, connection and document are
    /// always checked: a pending write is never redirected to whichever Revit or model is in front.
    /// </summary>
    public IReadOnlyList<string> Drift(ScopeToken? now, ScopeDependency on)
    {
        var why = new List<string>();
        if (now == null) { why.Add("no model is open"); return why; }
        if (now.InstanceId != InstanceId) why.Add("a different Revit is connected");
        if (now.ConnectionGeneration != ConnectionGeneration) why.Add("RevitFlux reconnected");
        if (now.DocumentToken != DocumentToken) why.Add("a different model is active");
        if (why.Count > 0) return why;
        if (on.HasFlag(ScopeDependency.Revision) && now.Revision != Revision) why.Add("the model changed");
        if (on.HasFlag(ScopeDependency.View) && now.ViewId != ViewId) why.Add("a different view is active");
        if (on.HasFlag(ScopeDependency.Selection) && now.SelectionDigest != SelectionDigest) why.Add("the selection changed");
        if (on.HasFlag(ScopeDependency.Links) && now.LinksDigest != LinksDigest) why.Add("a linked model moved or reloaded");
        if (on.HasFlag(ScopeDependency.Phase) && now.PhaseId != PhaseId) why.Add("the phase changed");
        if (on.HasFlag(ScopeDependency.Standard) && now.StandardVersion != StandardVersion) why.Add("the office standard changed");
        return why;
    }

    public ScopeToken With(long? revision = null, long? viewId = null, string? selectionDigest = null, string? linksDigest = null,
        long? phaseId = null, string? documentToken = null, long? connectionGeneration = null) =>
        new ScopeToken(InstanceId, connectionGeneration ?? ConnectionGeneration, documentToken ?? DocumentToken, ModelIdentity,
            revision ?? Revision, viewId ?? ViewId, phaseId ?? PhaseId, selectionDigest ?? SelectionDigest,
            linksDigest ?? LinksDigest, StandardVersion);
}

/// <summary>
/// Issues an opaque token per open document. Two models with the same title or a path that
/// was reused get different tokens; the token ends when the document closes and is never
/// reused, so nothing bound to it can carry over to a copy or a reopened file.
/// </summary>
public sealed class DocumentTokenTable
{
    private readonly object _lock = new object();
    private readonly List<(object doc, string token)> _open = new List<(object, string)>();
    private readonly Func<object, object, bool> _same;
    private long _counter;

    /// <param name="same">How the host tells two document handles apart (Revit: Document.Equals).</param>
    public DocumentTokenTable(Func<object, object, bool>? same = null) => _same = same ?? ReferenceEquals;

    /// <summary>The document's token, issuing one the first time it is seen.</summary>
    public string TokenOf(object doc)
    {
        lock (_lock)
        {
            foreach (var (d, t) in _open) if (_same(d, doc)) return t;
            var token = "doc-" + Interlocked.Increment(ref _counter) + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            _open.Add((doc, token));
            return token;
        }
    }

    /// <summary>The token already issued to this document, or null (never issues one).</summary>
    public string? Find(object doc)
    {
        lock (_lock)
        {
            foreach (var (d, t) in _open) if (_same(d, doc)) return t;
            return null;
        }
    }

    /// <summary>The document closed: its token is gone for good.</summary>
    public void Closed(object doc)
    {
        lock (_lock) _open.RemoveAll(e => _same(e.doc, doc));
    }

    public int Count { get { lock (_lock) return _open.Count; } }
}
