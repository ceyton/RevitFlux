using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Elements;

/// <summary>
/// Deletes one or more elements from the model.
/// Defaults to dryRun=true for safety — preview what would be deleted before committing.
/// Mirrors the fork's DeleteElementEventHandler logic.
/// </summary>
[ToolSafety(false, true)]
public class DeleteElementTool : ICortexTool
{
    public string Name => "delete_element";
    public string Category => "Elements";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Deletes one or more elements from the model. Defaults to dryRun=true: the preview lists every element the delete would remove, including dependents.";
    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        // Parse inputs
        var elementIdsToken = input["elementIds"];
        var dryRun = input["dryRun"]?.Value<bool>() ?? true;

        if (elementIdsToken == null || elementIdsToken.Type == JTokenType.Null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                "elementIds is required",
                suggestion: "Provide an array of element ID numbers: {\"elementIds\": [123, 456], \"dryRun\": true}");

        long[] rawIds;
        try
        {
            rawIds = elementIdsToken.ToObject<long[]>() ?? Array.Empty<long>();
        }
        catch
        {
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                "elementIds must be an array of numbers");
        }

        if (rawIds.Length == 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                "elementIds array must not be empty");

        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                "No active document in session");

        // Validate IDs and separate valid from invalid
        var validElements = new List<(ElementId Id, Element Elem)>();
        var invalidIds = new List<long>();

        foreach (var rawId in rawIds)
        {
#if REVIT2024_OR_GREATER
            var elementId = new ElementId(rawId);
#else
            var elementId = new ElementId((int)rawId);
#endif
            var elem = doc.GetElement(elementId);
            if (elem != null)
                validElements.Add((elementId, elem));
            else
                invalidIds.Add(rawId);
        }

        // Build preview info for each valid element
        var validInfo = validElements.Select(ve => new
        {
            elementId = GetElementIdLong(ve.Elem),
            name      = ve.Elem.Name,
            category  = ve.Elem.Category?.Name,
            uniqueId  = ve.Elem.UniqueId
        }).ToList();

        if (validElements.Count == 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                "No valid elements to delete",
                context: invalidIds.Count > 0
                    ? new Dictionary<string, object> { ["invalidIds"] = invalidIds }
                    : null);

        var requestedIds = validElements.Select(ve => ve.Id).ToList();

        // Probe the full cascade: delete AND commit inside a group that is rolled back. The
        // commit's regeneration deletes more (dimensions, tags, sketch lines...) that doc.Delete
        // does not return; DocumentChanged reports all of it. Elements exist again after the
        // rollback, so their names can be read.
        List<object> cascade;
        int cascadeCount;
        try
        {
            var all = DeleteCommitted(doc, requestedIds, keep: false, out var probeError);
            if (probeError != null)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                    $"Revit would roll back this deletion: {probeError}",
                    suggestion: "Nothing was deleted. Fix the reported problem first.");
            var requested = new HashSet<ElementId>(requestedIds);
            var dependents = all.Where(id => !requested.Contains(id)).ToList();
            cascadeCount = dependents.Count;
            cascade = dependents.Take(MaxListed)
                .Select(id => (object)Describe(doc, id))
                .ToList();
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"Failed to preview the deletion: {ex.Message}");
        }
        var listedNote = cascadeCount > MaxListed ? $"first {MaxListed} of {cascadeCount} listed" : null;

        if (dryRun)
        {
            return CortexResult<object>.Ok(new
            {
                message = $"DryRun: {validElements.Count} requested + {cascadeCount} dependent = {validElements.Count + cascadeCount} element(s) would be deleted. Set dryRun=false to execute.",
                dryRun     = true,
                wouldDelete = validInfo,
                dependentCount = cascadeCount,
                totalWouldDelete = validElements.Count + cascadeCount,
                dependents = cascade,
                dependentsListed = listedNote,
                invalidIds
            });
        }

        if (!session.RequestConfirmation("delete", validElements.Count + cascadeCount))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Operation cancelled by user");

        try
        {
            var deleted = DeleteCommitted(doc, requestedIds, keep: true, out var error);
            if (error != null)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                    $"Revit rolled back the deletion: {error}",
                    suggestion: "Fix the reported model errors and retry.");

            var extra = deleted.Count - validElements.Count - cascadeCount;
            return CortexResult<object>.Ok(new
            {
                message      = $"Deleted {deleted.Count} element(s): {validElements.Count} requested + {deleted.Count - validElements.Count} dependent.",
                dryRun       = false,
                deletedCount = deleted.Count,
                deletedElements = validInfo,
                dependents = cascade,
                dependentsListed = listedNote,
                unexpected = extra != 0 ? $"{extra} more than the preview" : null,
                invalidIds
            });
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown,
                $"Failed to delete elements: {ex.Message}");
        }
    }

    private const int MaxListed = 50;

    private static object Describe(Document doc, ElementId id)
    {
        var e = doc.GetElement(id);
        return new { elementId = ToolHelpers.GetElementIdValue(id), category = e?.Category?.Name, name = e?.Name };
    }

    /// <summary>
    /// Deletes and commits, returning every element id the commit removed. With keep=false the
    /// change is rolled back afterwards. error is set when Revit rolls the deletion back.
    /// </summary>
    private static List<ElementId> DeleteCommitted(Document doc, ICollection<ElementId> ids, bool keep, out string? error)
    {
        error = null;
        var deleted = new HashSet<ElementId>();
        void OnChanged(object? sender, Autodesk.Revit.DB.Events.DocumentChangedEventArgs e)
        {
            if (e.GetDocument().Equals(doc))
                foreach (var id in e.GetDeletedElementIds()) deleted.Add(id);
        }

        var app = doc.Application;
        app.DocumentChanged += OnChanged;
        // A probe is rolled back: the call report must not count it.
        var pause = keep ? null : CallReport.Current?.Pause();
        try
        {
            using var group = new TransactionGroup(doc, "RevitFlux: Delete Elements");
            group.Start();
            using (var tx = new Transaction(doc, "RevitFlux: Delete Elements"))
            {
                var failures = TransactionFailureHandling.SuppressWarnings(tx);
                tx.Start();
                foreach (var id in doc.Delete(ids)) deleted.Add(id);
                if (tx.Commit() != TransactionStatus.Committed)
                    error = TransactionFailureHandling.Describe(failures);
            }
            // The rollback below raises DocumentChanged too; it must not be counted.
            app.DocumentChanged -= OnChanged;
            if (keep && error == null) group.Assimilate();
            else group.RollBack();
        }
        finally
        {
            app.DocumentChanged -= OnChanged;
            pause?.Dispose();
        }
        return deleted.ToList();
    }

    private static long GetElementIdLong(Element elem)
    {
#if REVIT2024_OR_GREATER
        return elem.Id.Value;
#else
        return elem.Id.IntegerValue;
#endif
    }
}
