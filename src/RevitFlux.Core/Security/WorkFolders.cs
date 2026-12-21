using System;
using System.IO;

namespace RevitFlux.Core.Security;

/// <summary>
/// The folder RevitFlux writes pictures and other throw-away results to. It is the user's own temp
/// folder: Revit's temp folder is a subfolder per session that is removed when Revit closes.
/// </summary>
public static class WorkFolders
{
    public static string Temp => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp", "RevitFlux");

    public static string Images => Path.Combine(Temp, "images");
}
