using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using System;

namespace RevitFlux.Plugin.Commands;

[Transaction(TransactionMode.Manual)]
public class ToggleConnection : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            var app = RevitFluxApp.Instance;
            if (app == null)
            {
                TaskDialog.Show("RevitFlux", "Plugin not initialized.");
                return Result.Failed;
            }

            if (app.IsServiceRunning)
            {
                app.StopService();
            }
            else
            {
                // Pass active document so the session is initialized immediately
                var doc = commandData.Application.ActiveUIDocument?.Document;
                app.StartService(doc);
            }
            // The status panel shows the outcome instead of a dialog to click away.
            app.ShowStatusPanel();

            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            return Result.Failed;
        }
    }
}
