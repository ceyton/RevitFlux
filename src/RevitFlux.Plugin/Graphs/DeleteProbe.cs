using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using RevitFlux.Core.Session;

namespace RevitFlux.Plugin.Graphs;

/// <summary>
/// Deletes and commits inside a transaction group, collecting every element the commit removed
/// (regeneration removes dependents doc.Delete does not return). keep=false rolls it back: a
/// probe that shows the whole cascade without changing the model. Same method as delete_element.
/// </summary>
internal static class DeleteProbe
{
    public static List<ElementId> Run(Document doc, ICollection<ElementId> ids, bool keep, out string? error)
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
        var pause = keep ? null : CallReport.Current?.Pause();
        try
        {
            using var group = new TransactionGroup(doc, "RevitFlux: Delete Elements");
            group.Start();
            using (var tx = new Transaction(doc, "RevitFlux: Delete Elements"))
            {
                tx.Start();
                foreach (var id in doc.Delete(ids)) deleted.Add(id);
                var status = tx.Commit();
                if (status != TransactionStatus.Committed) error = $"Revit did not keep the deletion ({status})";
            }
            app.DocumentChanged -= OnChanged;
            if (keep && error == null)
            {
                if (group.Assimilate() != TransactionStatus.Committed) error = "Revit did not keep the deletion";
            }
            else group.RollBack();
        }
        finally
        {
            app.DocumentChanged -= OnChanged;
            pause?.Dispose();
        }
        return deleted.ToList();
    }
}
