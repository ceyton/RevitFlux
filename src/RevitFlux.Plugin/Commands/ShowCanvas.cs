using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitFlux.Plugin.Commands;

/// <summary>Ribbon button: opens the node canvas.</summary>
[Transaction(TransactionMode.ReadOnly)]
public class ShowCanvas : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var app = RevitFluxApp.Instance;
        if (app == null)
        {
            message = "RevitFlux is not initialized.";
            return Result.Failed;
        }
        app.ShowCanvas();
        return Result.Succeeded;
    }
}
