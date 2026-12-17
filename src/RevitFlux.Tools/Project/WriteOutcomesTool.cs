using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tasks;
using RevitFlux.Core.Tools;

namespace RevitFlux.Tools.Project;

/// <summary>Keyed writes (run_tool idempotencyKey): list them and settle unknown outcomes.
/// Reads only the journal (~/.revitflux/journal); never the model.</summary>
[ToolSafety(true, false)]
public class WriteOutcomesTool : ICortexTool
{
    public string Name => "write_outcomes";
    public string Category => "Project";
    public bool RequiresDocument => false;
    public bool IsDynamic => false;
    public string Description => "Writes sent with an idempotencyKey: list them, and settle one whose outcome is unknown after a crash.";

    public CortexResult<object> Execute(JObject input, CortexSession session) => OutcomeActions.Execute(input, session);
}
