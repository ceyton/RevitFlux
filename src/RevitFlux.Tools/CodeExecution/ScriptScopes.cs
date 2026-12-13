using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;

namespace RevitFlux.Tools.CodeExecution;

/// <summary>
/// Records the transactions and edit scopes a script creates (the source rewrite wraps each
/// <c>new Transaction(...)</c> in <see cref="Track{T}"/>), so the runner can close the ones the
/// script leaves open, whether it returns or throws. An open transaction left behind makes the
/// next script's transaction crash Revit.
/// </summary>
public sealed class ScriptScopes
{
    private readonly List<object> _items = new List<object>();

    /// <summary>What <see cref="CloseOpen"/> had to close, in plain words.</summary>
    public List<string> Closed { get; } = new List<string>();

    public T Track<T>(T scope) where T : class
    {
        if (scope != null) _items.Add(scope);
        return scope!;
    }

    /// <summary>Rolls back or cancels every tracked scope that is still open, newest first.</summary>
    public void CloseOpen()
    {
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            var item = _items[i];
            var label = item.GetType().Name;
            try
            {
                switch (item)
                {
                    case SubTransaction st when st.IsValidObject && st.GetStatus() == TransactionStatus.Started:
                        st.RollBack();
                        Closed.Add("SubTransaction rolled back");
                        break;
                    case Transaction t when t.IsValidObject && t.GetStatus() == TransactionStatus.Started:
                        label = "Transaction '" + t.GetName() + "'";
                        t.RollBack();
                        Closed.Add(label + " rolled back");
                        break;
                    case TransactionGroup g when g.IsValidObject && g.GetStatus() == TransactionStatus.Started:
                        label = "TransactionGroup '" + g.GetName() + "'";
                        g.RollBack();
                        Closed.Add(label + " rolled back");
                        break;
                    case EditScope es when es.IsValidObject && es.IsActive:
                        es.Cancel();
                        Closed.Add(label + " cancelled");
                        break;
                }
            }
            catch (Exception ex)
            {
                Closed.Add(label + " could not be closed: " + ex.Message);
            }
        }
        _items.Clear();
    }
}
