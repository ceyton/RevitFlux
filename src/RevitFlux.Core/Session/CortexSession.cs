using System;
using System.Threading;
using RevitFlux.Core.Caching;
using RevitFlux.Core.Discovery;
using RevitFlux.Core.Tasks;

namespace RevitFlux.Core.Session;

/// <summary>
/// Facade passed to every tool. Provides access to shared state,
/// document capabilities, and detected locale. Does NOT hold a
/// direct Revit Document reference — that lives in the Plugin layer.
/// Core has no Revit dependency.
/// </summary>
public class CortexSession
{
    public ISessionStore Store { get; }

    /// <summary>Answers declared ahead for Revit dialogs during calls (dialog_answers).</summary>
    public DialogAnswers Dialogs { get; } = new DialogAnswers();
    public DocumentCapabilities Capabilities { get; private set; }
    public string DetectedLocale { get; private set; }

    /// <summary>
    /// Tool-result cache. Always non-null. Plugin wires invalidation to Revit
    /// document events; in tests a default cache is created automatically.
    /// </summary>
    public IToolResultCache Cache { get; }

    /// <summary>
    /// Monotonic counter, bumped on each Revit DocumentChanged. Read by the
    /// router when consulting <see cref="Cache"/>; bumped by the Plugin's
    /// DocumentChangeWatcher. Tests can bump it directly via <see cref="BumpDocumentVersion"/>.
    /// </summary>
    public long DocumentVersion => Interlocked.Read(ref _documentVersion);
    private long _documentVersion;

    /// <summary>
    /// Atomically increment <see cref="DocumentVersion"/>. Returns the new value.
    /// </summary>
    public long BumpDocumentVersion() => Interlocked.Increment(ref _documentVersion);

    /// <summary>
    /// Confirmation callback for destructive operations.
    /// Set by Plugin layer to show TaskDialog. Tools call this before
    /// destructive actions. Returns true to proceed, false to cancel.
    /// Parameters: (actionVerb, elementCount, description) → bool? (null = "Yes to All" was clicked).
    /// No callback means nobody can be asked: the change is refused (never taken as consent).
    /// </summary>
    public Func<string, int, string?, bool?>? ConfirmAction { get; set; }

    /// <summary>
    /// Confirmation callback for critical operations. Critical operations must
    /// not expose batch approval modes such as "Yes to All" or "Auto"; null/false
    /// both cancel.
    /// </summary>
    public Func<string, int, string?, bool?>? CriticalConfirmAction { get; set; }

    /// <summary>
    /// Returns true once the caller of the running tool has timed out. Confirmations
    /// then fail closed, so a late click cannot run something already reported as failed.
    /// </summary>
    public Func<bool>? IsExecutionAbandoned { get; set; }

    /// <summary>
    /// When true, all subsequent confirmations are auto-approved until timeout.
    /// Set by "Yes to All" in the confirmation dialog. Expires after 120 seconds.
    /// The flag+timestamp pair must be read/written as a unit, otherwise a
    /// reader on a different thread can see the flag flipped to true while
    /// the timestamp is still the default DateTime.MinValue — which makes
    /// <c>(now - timestamp).TotalSeconds</c> huge and the check misfires.
    /// </summary>
    public bool ApproveAll
    {
        get
        {
            lock (_approveAllLock)
            {
                return _approveAll && (DateTime.UtcNow - _approveAllTimestamp).TotalSeconds < 120;
            }
        }
        set
        {
            lock (_approveAllLock)
            {
                _approveAll = value;
                if (value) _approveAllTimestamp = DateTime.UtcNow;
            }
        }
    }
    private readonly object _approveAllLock = new();
    private bool _approveAll;
    private DateTime _approveAllTimestamp;

    /// <summary>
    /// When true, confirmations are approved without asking ("Allow all changes until I stop").
    /// No timeout: it ends when the user clicks Stop in the status panel, the service turns
    /// off, or the document changes (Reinitialize). Critical confirmations still ask.
    /// </summary>
    public bool AutoMode
    {
        get { lock (_approveAllLock) { return _autoMode; } }
        set
        {
            lock (_approveAllLock)
            {
                if (_autoMode == value) return;
                _autoMode = value;
                if (value)
                {
                    _autoApproved = 0;
                    AutoModeSinceUtc = DateTime.UtcNow;
                }
            }
            try { AutoModeChanged?.Invoke(value); } catch { /* UI only */ }
        }
    }
    private bool _autoMode;
    private int _autoApproved;

    /// <summary>Changes approved without asking since Auto mode last turned on.</summary>
    public int AutoApproved { get { lock (_approveAllLock) return _autoApproved; } }

    public DateTime AutoModeSinceUtc { get; private set; }

    /// <summary>Raised when Auto mode turns on or off, on the thread that changed it.</summary>
    public event Action<bool>? AutoModeChanged;

    /// <summary>Raised after each approval without asking, for the status panel.</summary>
    public event Action? AutoModeActivity;

    /// <summary>True while batch_execute runs its calls: the dialog then offers
    /// "Allow the rest of this batch".</summary>
    public bool InBatch { get; set; }

    public CortexSession(ISessionStore store)
        : this(store, new ToolResultCache())
    {
    }

    public CortexSession(ISessionStore store, IToolResultCache cache)
    {
        Store = store;
        Cache = cache;
        Capabilities = new DocumentCapabilities();
        DetectedLocale = "en";
    }

    /// <summary>Which Revit process this is; part of every scope.</summary>
    public string InstanceId { get; set; } = "revit-" + System.Diagnostics.Process.GetCurrentProcess().Id;

    /// <summary>Bumped each time the bridge restarts (Switch off/on): requests bound to an
    /// earlier connection never run against the new one.</summary>
    public long ConnectionGeneration => Interlocked.Read(ref _connectionGeneration);
    private long _connectionGeneration = 1;
    public long BumpConnectionGeneration() => Interlocked.Increment(ref _connectionGeneration);

    /// <summary>Token of the active open document (issued by the plugin on the Revit thread);
    /// null when no model is active. Read from any thread.</summary>
    public string? DocumentToken { get => Volatile.Read(ref _documentToken); set => Volatile.Write(ref _documentToken, value); }
    private string? _documentToken;

    /// <summary>Durable model identity, informational (central GUID, path or unsaved title).</summary>
    public string ModelIdentity { get; set; } = "";

    /// <summary>The active view, set by the plugin on view activation.</summary>
    public long? ActiveViewId { get; set; }

    /// <summary>
    /// The active model's revision as the assistant sees it: bumped by every committed, undone
    /// or redone change, never by a preview or probe that was rolled back. Replies that changed
    /// the model carry it; a write sent with ifRevision runs only while it is unchanged.
    /// </summary>
    public long ModelRevision => Interlocked.Read(ref _modelRevision);
    private long _modelRevision;
    public long BumpModelRevision() => Interlocked.Increment(ref _modelRevision);

    /// <summary>True while a preview runs (its changes are rolled back): the revision stays.</summary>
    /// <summary>A trial run (a predicted graph output) is going on: confirmations are declined, never shown.</summary>
    public bool DeclineConfirmations { get; set; }

    public bool InPreview { get => Volatile.Read(ref _inPreview) != 0; set => Volatile.Write(ref _inPreview, value ? 1 : 0); }
    private int _inPreview;

    /// <summary>Bumped when Revit's selection changes (SelectionChanged, Revit 2023+).</summary>
    public long SelectionVersion => Interlocked.Read(ref _selectionVersion);
    private long _selectionVersion;
    public long BumpSelectionVersion() => Interlocked.Increment(ref _selectionVersion);

    /// <summary>The scope a request made now would bind to; null without an active model.</summary>
    public ScopeToken? CurrentScope()
    {
        var doc = DocumentToken;
        return doc == null ? null : new ScopeToken(InstanceId, ConnectionGeneration, doc, ModelIdentity, ModelRevision, ActiveViewId,
            selectionDigest: "s" + SelectionVersion);
    }

    /// <summary>Who may change what: Inspect, Review (default) or a short Delegated policy.</summary>
    public Authority Authority { get; } = new Authority();

    /// <summary>Steps of recent tasks, for the status panel (memory only).</summary>
    public TaskTrail Trail { get; } = new TaskTrail();

    /// <summary>Outcomes of writes sent with an idempotency key. Null: not recorded.</summary>
    public OutcomeJournal? Journal { get; set; }

    /// <summary>Same model, features read again: nothing else in the session changes.</summary>
    public void UpdateCapabilities(DocumentCapabilities capabilities) => Capabilities = capabilities;

    private volatile bool _awaitingAnswer;
    /// <summary>True while a confirmation dialog is open.</summary>
    public bool AwaitingAnswer => _awaitingAnswer;

    private T Ask<T>(Func<T> ask)
    {
        _awaitingAnswer = true;
        try { return ask(); }
        finally { _awaitingAnswer = false; }
    }

    /// <summary>The caller stopped waiting: a yes no longer counts, and the reply must not call it a no.</summary>
    private static bool TooLate(string what)
    {
        if (CallReport.Current is { } report)
        {
            report.AnswerTooLate = true;
            report.NoteApproval($"Answer not used, the call had timed out: {what}");
        }
        return false;
    }

    public void Reinitialize(DocumentCapabilities capabilities, string locale)
    {
        Store.Clear();
        Capabilities = capabilities;
        DetectedLocale = locale;

        // Switching/reopening a document invalidates everything that's not
        // session-immutable. Session entries (e.g. project_info if we cached it
        // for the SAME doc) would be stale here too — be conservative and
        // drop them all on document boundary.
        Cache.InvalidateAll();
        BumpDocumentVersion();
        AutoMode = false;
    }

    /// <summary>
    /// Ask user to confirm a destructive operation. Returns true if confirmed or no callback set.
    /// If "Yes to All" was previously clicked, auto-approves for 120 s.
    /// If "Auto" mode is active, auto-approves indefinitely until the user clicks Stop Auto.
    /// Critical confirmations ignore automatic approval modes and require a real callback.
    /// </summary>
    /// <param name="action">Action verb: "delete", "rename", "replace compound structure", etc.</param>
    /// <param name="elementCount">Number of elements affected.</param>
    /// <param name="description">Optional detailed description of what will happen.</param>
    /// <param name="critical">If true, bypasses ApproveAll and fails closed when no callback is available.</param>
    public bool RequestConfirmation(
        string action,
        int elementCount,
        string? description = null,
        bool critical = false)
    {
        if (elementCount <= 0) return true;
        if (IsExecutionAbandoned?.Invoke() == true) return TooLate($"{action} ({elementCount})");
        // A trial run that is rolled back never asks the architect anything: it is declined.
        if (DeclineConfirmations) return false;
        var what = $"{action} ({elementCount})";
        // An answer counts only for the model it was asked about.
        var askedIn = DocumentToken;
        if (!critical && AutoMode)
        {
            lock (_approveAllLock) _autoApproved++;
            CallReport.Current?.NoteApproval($"Approved automatically: {what}");
            try { AutoModeActivity?.Invoke(); } catch { /* UI only */ }
            return true;
        }
        if (!critical && ApproveAll)
        {
            CallReport.Current?.NoteApproval($"Approved with the rest of the batch: {what}");
            return true;
        }
        if (critical)
        {
            if (CriticalConfirmAction == null) return false;
            var criticalResult = Ask(() => CriticalConfirmAction.Invoke(action, elementCount, description));
            if (criticalResult == true && IsExecutionAbandoned?.Invoke() == true) return TooLate(what);
            var allowed = criticalResult == true && !ScopeMoved(askedIn, what);
            CallReport.Current?.NoteApproval($"{(allowed ? "You allowed" : "You declined")}: {what}");
            return allowed;
        }

        // The dialog may also turn AutoMode on ("Allow all changes until I stop"): that
        // returns true here and the session state carries the rest.
        // Nobody to ask is not a yes.
        if (ConfirmAction == null)
        {
            CallReport.Current?.NoteApproval($"Not confirmed (no dialog available): {what}");
            return false;
        }
        var result = Ask(() => ConfirmAction.Invoke(action, elementCount, description));
        if (result != false && IsExecutionAbandoned?.Invoke() == true) return TooLate(what);
        if (ScopeMoved(askedIn, what)) return false;
        if (result == null)
        {
            // null = "Allow the rest of this batch".
            ApproveAll = true;
            CallReport.Current?.NoteApproval($"You allowed the rest of the batch: {what}");
            return true;
        }
        CallReport.Current?.NoteApproval($"{(result.Value ? "You allowed" : "You declined")}: {what}");
        return result.Value;
    }

    private bool ScopeMoved(string? askedIn, string what)
    {
        if (DocumentToken == askedIn) return false;
        CallReport.Current?.NoteApproval($"Answer ignored: the active model changed while asking: {what}");
        return true;
    }

    /// <summary>
    /// Resets both transient confirmation modes. Use this only for explicit stop
    /// or session-boundary paths; the router clears ApproveAll directly after
    /// each tool so AutoMode can remain active.
    /// </summary>
    public void ResetApproveAll()
    {
        ApproveAll = false;
        AutoMode = false;
    }
}
