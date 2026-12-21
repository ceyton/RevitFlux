using System;
using Autodesk.Revit.DB;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;

namespace RevitFlux.Tools.LinkedFiles;

/// <summary>
/// Loading and unloading a Revit link. Revit refuses both while any transaction is open and clears
/// the undo history, so callers open none and say so in the confirmation.
/// </summary>
internal static class LinkLoading
{
    public const string UndoNote = "Revit clears the undo history: this and earlier changes cannot be undone.";

    /// <summary>The path as the user knows it; "" when Revit has none to give.</summary>
    public static string PathOf(RevitLinkType? type)
    {
        try
        {
            var path = type?.GetExternalFileReference()?.GetAbsolutePath();
            return path == null ? "" : ModelPathUtils.ConvertModelPathToUserVisiblePath(path);
        }
        catch { return ""; }
    }

    /// <summary>Checked before asking the user. A batch or graph holds a transaction group open,
    /// which IsModifiable does not show.</summary>
    public static CortexResult<object>? Blocked(Document doc, CortexSession session) => doc.IsModifiable || session.InBatch
        ? CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
            "Revit loads and unloads links only while no change is open in the model: nothing was done.",
            suggestion: "Call it on its own, not inside batch_execute or a graph.")
        : null;

    /// <summary>Revit reports a link it could not load in the result, not as an exception.</summary>
    public static CortexResult<object>? Problem(LinkLoadResult result) => LinkLoadResult.IsCodeSuccess(result.LoadResult)
        ? null
        : CortexResult<object>.Fail(CortexErrorCode.Unknown, $"Revit did not load the link: {result.LoadResult}");
}
