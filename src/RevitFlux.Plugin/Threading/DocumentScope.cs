using Autodesk.Revit.DB;

namespace RevitFlux.Plugin.Threading;

/// <summary>Revit side of a task's scope: durable model identity and the active view.</summary>
internal static class DocumentScope
{
    public static (string identity, long? viewId) Describe(object document)
    {
        if (document is not Document doc) return ("", null);
        return (IdentityOf(doc), ActiveViewOf(doc));
    }

    public static string IdentityOf(Document doc)
    {
        try
        {
            if (doc.IsWorkshared)
            {
                var central = doc.GetWorksharingCentralModelPath();
                if (central != null) return "central:" + ModelPathUtils.ConvertModelPathToUserVisiblePath(central);
            }
            if (!string.IsNullOrEmpty(doc.PathName)) return "path:" + doc.PathName;
        }
        catch { /* identity is informational */ }
        return "unsaved:" + doc.Title;
    }

    public static long? ActiveViewOf(Document doc)
    {
        try
        {
            var id = doc.ActiveView?.Id;
            if (id == null) return null;
#if REVIT2024_OR_GREATER
            return id.Value;
#else
            return id.IntegerValue;
#endif
        }
        catch { return null; }
    }
}
