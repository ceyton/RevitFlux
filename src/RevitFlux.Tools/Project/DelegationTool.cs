using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tasks;
using RevitFlux.Core.Tools;

namespace RevitFlux.Tools.Project;

/// <summary>Short-lived permission for named low-risk operations, granted by the user in Revit.
/// Changes only RevitFlux's own state, never the model.</summary>
[ToolSafety(true, false)]
public class DelegationTool : ICortexTool
{
    public string Name => "delegation";
    public string Category => "Project";
    public bool RequiresDocument => false;
    public bool IsDynamic => false;
    public string Description => "Ask the user to let named low-risk operations run without a dialog for a while; status; stop.";

    public CortexResult<object> Execute(JObject input, CortexSession session) => DelegationActions.Execute(input, session);
}
