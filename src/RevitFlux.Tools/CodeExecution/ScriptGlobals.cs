using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitFlux.Tools.CodeExecution;

/// <summary>
/// Variables injected into every script executed by send_code_to_revit.
/// Property names are lowercase to match CLAUDE.md conventions.
/// Works on both net48 (CodeDom) and net8+ (Roslyn).
/// </summary>
public class ScriptGlobals
{
    public Document document { get; set; } = null!;
    public UIDocument uiDocument { get; set; } = null!;
    public Autodesk.Revit.ApplicationServices.Application app { get; set; } = null!;
    /// <summary>Preprocessor for SketchEditScope.Commit(failures) and transactions: deletes
    /// warnings, rolls back on errors and keeps their text in failures.Errors.</summary>
    public Utilities.TransactionFailureHandling.FailureCapture failures { get; set; } = new Utilities.TransactionFailureHandling.FailureCapture();
    public ScriptFiles files { get; set; } = null!;
    /// <summary>Inputs passed with the call (args), so a kept script can be reused with new values.</summary>
    public Newtonsoft.Json.Linq.JObject args { get; set; } = new Newtonsoft.Json.Linq.JObject();
    /// <summary>The script opens its own Transaction or TransactionGroup.</summary>
    public bool opensOwnTransaction { get; set; }
}
