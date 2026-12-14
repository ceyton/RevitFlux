using System;
using Autodesk.Revit.UI;
using RevitFlux.Core.Session;

namespace RevitFlux.Plugin.UI;

/// <summary>
/// The Revit dialog that asks before a change that deletes, replaces or overwrites work.
/// Called from <see cref="CortexSession.RequestConfirmation"/> on Revit's thread, before the
/// tool opens its transaction. Cancel is the default button.
/// </summary>
public static class ConfirmationHelper
{
    /// <returns>true = allow, false = cancel, null = allow the rest of this batch.
    /// "Allow all changes until I stop" turns <see cref="CortexSession.AutoMode"/> on and returns true.</returns>
    public static bool? Confirm(string action, int elementCount, string? description, CortexSession session)
    {
        if (elementCount <= 0) return true;

        var dialog = NewDialog("Allow this change?", action, elementCount, description);
        dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "Allow", "Only this change");
        if (session.InBatch)
            dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink2, "Allow the rest of this batch",
                "Later changes in the same batch run without asking");
        dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink3, "Allow all changes until I stop",
            "Stop it from the RevitFlux status panel. It also ends when RevitFlux turns off or the model changes.");
        dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink4, "Cancel", "Nothing changes");
        dialog.DefaultButton = TaskDialogResult.CommandLink4;

        switch (ShowOwn(dialog))
        {
            case TaskDialogResult.CommandLink1: return true;
            case TaskDialogResult.CommandLink2: return null;
            case TaskDialogResult.CommandLink3:
                session.AutoMode = true;
                return true;
            default: return false;
        }
    }

    /// <summary>Critical changes (saving over files and the like) always ask, even in Auto mode.</summary>
    public static bool? ConfirmCritical(string action, int elementCount, string? description)
    {
        if (elementCount <= 0) return true;

        var dialog = NewDialog("Allow this change?", action, elementCount, description);
        dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "Allow", "This change always asks");
        dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink2, "Cancel", "Nothing changes");
        dialog.DefaultButton = TaskDialogResult.CommandLink2;
        return ShowOwn(dialog) == TaskDialogResult.CommandLink1;
    }

    private static TaskDialog NewDialog(string title, string action, int count, string? description)
    {
        var tool = CallReport.Current?.Tool;
        var dialog = new TaskDialog(title)
        {
            MainInstruction = $"The assistant wants to {action}",
            MainContent = $"{count} element{(count == 1 ? "" : "s")}"
                          + (string.IsNullOrEmpty(description) ? "" : Environment.NewLine + Environment.NewLine + description),
            CommonButtons = TaskDialogCommonButtons.None,
            AllowCancellation = true
        };
        if (!string.IsNullOrEmpty(tool)) dialog.FooterText = $"Tool: {tool}";
        return dialog;
    }

    /// <summary>True while RevitFlux shows its own dialog: the dialog hook does not report it.</summary>
    [ThreadStatic] internal static bool ShowingOwnDialog;

    private static TaskDialogResult ShowOwn(TaskDialog dialog)
    {
        ShowingOwnDialog = true;
        try { return dialog.Show(); }
        finally { ShowingOwnDialog = false; }
    }
}
