using System;
using Autodesk.Revit.DB;
using RevitFlux.Core.Results;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.CodeExecution;

/// <summary>Runs a compiled script under the requested transaction mode.</summary>
internal static class ScriptTransactionRunner
{
    /// <summary>The commit regenerates the model, which can take longer than the script itself.</summary>
    private static TransactionStatus Timed(Func<TransactionStatus> commit)
    {
        using (Core.Metrics.Phase.Time("commit")) return commit();
    }

    /// <summary>
    /// Returns null on success (with <paramref name="result"/> set), or the failure. Exceptions
    /// from the script propagate, but only after every scope the script opened is closed and
    /// the runner's own transaction or group is rolled back.
    /// </summary>
    public static CortexResult<object>? Run(
        Document document, ScriptTransactionMode mode, Func<object?> script, ScriptScopes scopes,
        out object? result, bool opensOwnTransaction = false)
    {
        result = null;

        // An earlier script or an edit in Revit left a transaction open. Starting another one
        // on top is what crashed Revit, so refuse instead.
        if (document.IsModifiable)
            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                "A transaction is still open in this document, so the script was not run.",
                suggestion: "Finish or cancel the current edit in Revit (sketch mode, edit group, open dialog), then retry.");

        Func<object?> guarded = () =>
        {
            try { using (Core.Metrics.Phase.Time("script")) return script(); }
            finally { scopes.CloseOpen(); }
        };

        switch (mode)
        {
            case ScriptTransactionMode.Manual:
                result = guarded();
                return null;

            case ScriptTransactionMode.ReadOnly:
                // Everything is rolled back, including transactions the script commits itself.
                // Without its own transactions the script gets one, so it can try changes.
                using (var group = new TransactionGroup(document, "RevitFlux: Read-only Script"))
                {
                    group.Start();
                    try
                    {
                        if (opensOwnTransaction) result = guarded();
                        else
                        {
                            using var tx = new Transaction(document, "RevitFlux: Read-only Script");
                            TransactionFailureHandling.SuppressWarnings(tx);
                            tx.Start();
                            try { result = guarded(); }
                            finally { if (tx.GetStatus() == TransactionStatus.Started) tx.RollBack(); }
                        }
                    }
                    finally
                    {
                        if (group.GetStatus() == TransactionStatus.Started) group.RollBack();
                    }
                }
                return null;

            case ScriptTransactionMode.Group:
                using (var group = new TransactionGroup(document, "RevitFlux: Script Group"))
                {
                    group.Start();
                    try
                    {
                        result = guarded();
                        if (group.GetStatus() == TransactionStatus.Started
                            && Timed(() => group.Assimilate()) != TransactionStatus.Committed)
                        {
                            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                                "Revit rolled back the script transaction group on commit.",
                                suggestion: "Fix the reported model errors and retry.");
                        }
                    }
                    catch
                    {
                        if (group.GetStatus() == TransactionStatus.Started) group.RollBack();
                        throw;
                    }
                }
                return null;

            default:
                using (var tx = new Transaction(document, "RevitFlux: Script"))
                {
                    var failures = TransactionFailureHandling.SuppressWarnings(tx);
                    tx.Start();
                    try
                    {
                        result = guarded();
                        if (tx.GetStatus() == TransactionStatus.Started
                            && Timed(() => tx.Commit()) != TransactionStatus.Committed)
                        {
                            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                                $"Revit rolled back the script transaction: {TransactionFailureHandling.Describe(failures)}",
                                suggestion: "The script triggered a Revit error during commit. Fix the reported model errors and retry.");
                        }
                    }
                    catch
                    {
                        if (tx.GetStatus() == TransactionStatus.Started) tx.RollBack();
                        throw;
                    }
                }
                return null;
        }
    }
}
