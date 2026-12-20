using System;
using Autodesk.Revit.DB;
using RevitFlux.Core.Results;

namespace RevitFlux.Tools.LinkedFiles;

/// <summary>
/// Loading and unloading a Revit link. Revit refuses both while any transaction is open and clears
/// the undo history, so callers open none and say so in the confirmation.
/// </summary>
internal static class LinkLoading
{
    public const string UndoNote = "Revit clears the undo history: this and earlier changes cannot be undone.";

    /// <summary>Runs a load with no transaction open; null when the link is loaded, else what to reply.</summary>
    public static CortexResult<object>? Load(Document doc, Func<LinkLoadResult> load)
    {
        var open = Blocked(doc);
        return open ?? Problem(load());
    }

    public static CortexResult<object>? Blocked(Document doc) => doc.IsModifiable
        ? CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
            "Revit loads and unloads links only while no change is open in the model: nothing was done.",
            suggestion: "Call it on its own, not inside batch_execute or a graph.")
        : null;

    /// <summary>Revit reports a link it could not load in the result, not as an exception.</summary>
    public static CortexResult<object>? Problem(LinkLoadResult result) => LinkLoadResult.IsCodeSuccess(result.LoadResult)
        ? null
        : CortexResult<object>.Fail(CortexErrorCode.Unknown, $"Revit did not load the link: {result.LoadResult}");
}
