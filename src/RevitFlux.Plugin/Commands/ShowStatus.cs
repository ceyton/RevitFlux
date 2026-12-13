using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitFlux.Plugin.Commands;

/// <summary>Ribbon button: shows the floating status panel again.</summary>
[Transaction(TransactionMode.ReadOnly)]
public class ShowStatus : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var app = RevitFluxApp.Instance;
        if (app == null)
        {
            message = "RevitFlux is not initialized.";
            return Result.Failed;
        }
        app.ShowStatusPanel();
        return Result.Succeeded;
    }
}
