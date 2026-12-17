using System;
using System.Diagnostics;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;

namespace RevitFlux.Plugin.Threading;

/// <summary>
/// Runs a preview inside a transaction group that is always rolled back. A tool's own preview
/// path should not write; this makes sure that, even when one does (a bug, an unexpected alias),
/// nothing reaches the model or Revit's undo list. The reply says when a rollback undid writes.
/// </summary>
internal static class PreviewSandbox
{
    public static CortexResult<object> Run(Document doc, Func<CortexResult<object>> execute)
    {
        // A read-only document, or one already inside a transaction, cannot take a group.
        if (doc.IsReadOnly || doc.IsModifiable) return execute();
        var report = CallReport.Current;
        CortexResult<object> result;
        bool wrote;
        using (var group = new TransactionGroup(doc, "RevitFlux: Preview"))
        {
            group.Start();
            try
            {
                result = execute();
            }
            finally
            {
                wrote = report?.HasChanges == true;
                if (group.HasStarted() && !group.HasEnded()) group.RollBack();
            }
        }
        if (!wrote) return result;
        Trace.WriteLine("[RevitFlux] A preview wrote to the model; the sandbox rolled it back.");
        return CortexResult<object>.WithFields(result, new JObject
        {
            ["previewRolledBack"] = "This preview changed the model; all of it was rolled back."
        });
    }
}
