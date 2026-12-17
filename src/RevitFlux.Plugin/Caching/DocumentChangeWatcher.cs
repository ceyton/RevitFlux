using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using RevitFlux.Core.Caching;
using RevitFlux.Core.Session;

namespace RevitFlux.Plugin.Caching;

/// <summary>
/// Subscribes to Revit document events and forwards them to a
/// <see cref="CacheInvalidator"/>. Tests cover the invalidation logic via
/// <c>CacheInvalidator</c> directly; this class is just the Revit glue.
/// </summary>
public class DocumentChangeWatcher : IDisposable
{
    private readonly CacheInvalidator _invalidator;
    private readonly CortexSession _session;
    private ControlledApplication? _attachedTo;
    private bool _disposed;

    private readonly Func<object, string?>? _tokenOf;

    /// <param name="tokenOf">The open document's token (null for documents RevitFlux has not seen):
    /// changes go to that model's index, when it has one.</param>
    public DocumentChangeWatcher(CortexSession session, Func<object, string?>? tokenOf = null)
    {
        _session = session;
        _invalidator = new CacheInvalidator(session);
        _tokenOf = tokenOf;
    }

    /// <summary>
    /// Subscribe to Revit document events. Idempotent.
    /// </summary>
    public void Attach(ControlledApplication application)
    {
        if (_attachedTo != null) return;
        application.DocumentChanged += OnRevitDocumentChanged;
        application.DocumentSaved += OnRevitDocumentSaved;
        application.DocumentSynchronizedWithCentral += OnRevitDocumentSynchronized;
        _attachedTo = application;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var app = _attachedTo;
        _attachedTo = null;
        if (app == null) return;

        try
        {
            app.DocumentChanged -= OnRevitDocumentChanged;
            app.DocumentSaved -= OnRevitDocumentSaved;
            app.DocumentSynchronizedWithCentral -= OnRevitDocumentSynchronized;
        }
        catch
        {
            // Detach is best-effort — Revit may have already torn down the app.
        }
    }

    private void OnRevitDocumentChanged(object? sender, DocumentChangedEventArgs e)
    {
        try { _invalidator.OnDocumentChanged(); }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine(
                $"[RevitFlux] Cache invalidation failed on DocumentChanged: {ex.Message}");
        }

        try { NoteRevision(e); }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[RevitFlux] Revision update failed: {ex.Message}");
        }

        try { ForwardToIndex(e); }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[RevitFlux] Index update failed: {ex.Message}");
        }

        var report = CallReport.Current;
        if (report == null) return;
        try { Record(report, e, _session.Store.Get<object>("activeDocument") as Document); }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[RevitFlux] Change report failed: {ex.Message}");
        }
    }

    /// <summary>
    /// The active model's revision moves with every change that stays: not while a preview runs
    /// or a probe is paused (both are rolled back), not for another open document.
    /// </summary>
    private void NoteRevision(DocumentChangedEventArgs e)
    {
        if (_session.InPreview || CallReport.Current?.IsPaused == true) return;
        var token = _tokenOf?.Invoke(e.GetDocument());
        if (token != null && token != _session.DocumentToken) return;
        _session.BumpModelRevision();
    }

    /// <summary>
    /// Read only: the changed ids go to the model's index, which reads them again in idle slices
    /// (deletions leave at once, using what the index knew). Undo, redo and rolled-back preview
    /// groups report their ids the same way, so the index follows them too.
    /// </summary>
    private void ForwardToIndex(DocumentChangedEventArgs e)
    {
        if (_tokenOf == null) return;
        var doc = e.GetDocument();
        var token = _tokenOf(doc);
        if (token == null || Core.Index.ModelIndexRegistry.Shared.Find(token) == null) return;
        Core.Index.ModelIndexRegistry.Shared.Changed(token,
            e.GetAddedElementIds().Select(Id), e.GetModifiedElementIds().Select(Id), e.GetDeletedElementIds().Select(Id));
    }

    /// <summary>
    /// Adds the changes of one transaction to the running call's report. Family documents a
    /// tool edits in the background are skipped; elements without a category (sketch planes,
    /// internal helpers) are not counted, so the numbers match what the user sees.
    /// </summary>
    private static void Record(CallReport report, DocumentChangedEventArgs e, Document? active)
    {
        var doc = e.GetDocument();
        if (doc.IsFamilyDocument && (active == null || !doc.Equals(active))) return;

        var added = Visible(doc, e.GetAddedElementIds());
        var modified = Visible(doc, e.GetModifiedElementIds());
        var deleted = e.GetDeletedElementIds().Select(Id);
        if (e.Operation == UndoOperation.TransactionCommitted || e.Operation == UndoOperation.TransactionRedone)
            report.AddChanges(added, modified, deleted);
        else
            report.UndoChanges(added, modified, deleted);
    }

    /// <summary>
    /// Records the warnings the model has before a write tool runs, so the call reports only the
    /// ones it causes. Read at commit time instead, the new warning would already be in the list.
    /// </summary>
    public static void LoadWarningBaseline(CallReport report, Document doc)
    {
        try
        {
            report.SetBaseline(doc.GetWarnings().Select(w => new KeyValuePair<string, IEnumerable<long>>(
                w.GetFailureDefinitionId().Guid.ToString(),
                w.GetFailingElements().Select(Id).ToList())));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[RevitFlux] Warning snapshot failed: {ex.Message}");
        }
    }

    public static bool Exists(Document doc, long id) =>
#if REVIT2024_OR_GREATER
        doc.GetElement(new ElementId(id)) != null;
#else
        doc.GetElement(new ElementId((int)id)) != null;
#endif

    private static List<long> Visible(Document doc, ICollection<ElementId> ids) =>
        ids.Where(id => doc.GetElement(id)?.Category != null).Select(Id).ToList();

    private static long Id(ElementId id) =>
#if REVIT2024_OR_GREATER
        id.Value;
#else
        id.IntegerValue;
#endif

    private void OnRevitDocumentSaved(object? sender, DocumentSavedEventArgs e)
    {
        try { _invalidator.OnDocumentSaved(); }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine(
                $"[RevitFlux] Cache invalidation failed on DocumentSaved: {ex.Message}");
        }
    }

    private void OnRevitDocumentSynchronized(object? sender, DocumentSynchronizedWithCentralEventArgs e)
    {
        try
        {
            _invalidator.OnDocumentSynchronized();
            // Other people's changes arrive without a full list of ids: read the model again.
            if (_tokenOf?.Invoke(e.Document) is { } token)
                Core.Index.ModelIndexRegistry.Shared.Invalidate(token, "synchronized with central");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine(
                $"[RevitFlux] Cache invalidation failed on DocumentSynchronized: {ex.Message}");
        }
    }
}
