using System;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitFlux.Plugin.UI;

namespace RevitFlux.Plugin.Commands;

[Transaction(TransactionMode.Manual)]
public class OpenSettings : IExternalCommand
{
    private static SettingsWindow? _window;

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var app = RevitFluxApp.Instance;
        if (app == null)
        {
            message = "RevitFlux is not initialized.";
            return Result.Failed;
        }
        ShowWindow(app, commandData.Application.Application.VersionNumber, commandData.Application.MainWindowHandle);
        return Result.Succeeded;
    }

    /// <summary>Opens the settings window, or brings it forward. Revit's UI thread only.</summary>
    internal static void ShowWindow(RevitFluxApp app, string revitVersion, IntPtr owner)
    {
        if (_window != null)
        {
            if (_window.WindowState == System.Windows.WindowState.Minimized)
                _window.WindowState = System.Windows.WindowState.Normal;
            _window.Activate();
            return;
        }

        var host = new RevitSettingsHost(app, revitVersion);
        _window = new SettingsWindow(host);
        _ = new System.Windows.Interop.WindowInteropHelper(_window) { Owner = owner };
        _window.Closed += (_, _) => _window = null;
        _window.Show();
    }
}
