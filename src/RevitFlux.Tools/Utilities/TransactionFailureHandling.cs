using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitFlux.Core.Session;

namespace RevitFlux.Tools.Utilities;

/// <summary>
/// Centralized failure handling for tool transactions. Without a preprocessor,
/// any Revit warning raised during Commit() opens a modal TaskDialog on the UI
/// thread, freezing the MCP bridge until a human clicks it. SuppressWarnings
/// installs a preprocessor that deletes warnings and rolls the transaction back
/// on errors — both without UI. After Commit(), callers must check the returned
/// TransactionStatus: a rolled-back commit surfaces the captured errors as a
/// structured failure instead of a silent success.
/// </summary>
public static class TransactionFailureHandling
{
    /// <summary>
    /// Installs the warning-suppressing preprocessor on the transaction.
    /// Call after creating the transaction (before or after Start()).
    /// Returns the capture object: after a Commit() that does not return
    /// TransactionStatus.Committed, <see cref="FailureCapture.Errors"/> holds
    /// the Revit error descriptions for the Fail message.
    /// </summary>
    public static FailureCapture SuppressWarnings(Transaction tx)
    {
        var capture = new FailureCapture();
        var options = tx.GetFailureHandlingOptions();
        options.SetFailuresPreprocessor(capture);
        options.SetClearAfterRollback(true);
        tx.SetFailureHandlingOptions(options);
        return capture;
    }

    /// <summary>Compact "; "-joined summary of captured errors for Fail messages.</summary>
    public static string Describe(FailureCapture capture)
    {
        if (capture.Errors.Count == 0)
            return "Revit rolled back the transaction (no error description available)";
        var take = capture.Errors.Count > 3 ? 3 : capture.Errors.Count;
        var head = string.Join("; ", capture.Errors.GetRange(0, take));
        return capture.Errors.Count > take ? head + $"; (+{capture.Errors.Count - take} more)" : head;
    }

    public sealed class FailureCapture : IFailuresPreprocessor
    {
        public List<string> Errors { get; } = new List<string>();
        public int WarningsSuppressed { get; private set; }

        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            var hasError = false;
            List<FailureMessageAccessor>? warnings = null;
            foreach (var failure in failuresAccessor.GetFailureMessages())
            {
                var severity = failure.GetSeverity();
                if (severity == FailureSeverity.Warning)
                {
                    WarningsSuppressed++;
                    (warnings ??= new List<FailureMessageAccessor>()).Add(failure);
                }
                else if (severity == FailureSeverity.Error
                         || severity == FailureSeverity.DocumentCorruption)
                {
                    hasError = true;
                    Errors.Add(failure.GetDescriptionText());
                }
            }

            if (warnings != null)
            {
                // Read before deleting. A rolled-back transaction leaves nothing to warn about.
                if (!hasError) Report(failuresAccessor.GetDocument(), warnings);
                foreach (var warning in warnings) failuresAccessor.DeleteWarning(warning);
            }

            return hasError
                ? FailureProcessingResult.ProceedWithRollBack
                : FailureProcessingResult.Continue;
        }

        /// <summary>Passes the warnings to the call's report, without those the model already had.</summary>
        private static void Report(Document doc, List<FailureMessageAccessor> warnings)
        {
            var report = CallReport.Current;
            if (report == null) return;
            try
            {
                // The plugin snapshots the model's warnings before a write tool starts. Without
                // it (a tool marked read-only that writes), report every warning: reading the list
                // now would already include the new ones.
                foreach (var warning in warnings)
                {
                    report.AddWarning(warning.GetFailureDefinitionId().Guid.ToString(),
                        warning.GetDescriptionText(),
                        warning.GetFailingElementIds().Select(ToolHelpers.GetElementIdValue).ToList());
                }
            }
            catch (Exception ex)
            {
                // The report is extra: never let it break a commit.
                System.Diagnostics.Trace.WriteLine($"[RevitFlux] Warning report failed: {ex.Message}");
            }
        }
    }
}
