using Newtonsoft.Json.Linq;
using RevitFlux.Core.Memory;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Project;

/// <summary>Learning from the architect's corrections, with their permission; kept on this
/// computer. Never changes the model.</summary>
[ToolSafety(true, false)]
public class CorrectionsTool : ICortexTool
{
    public string Name => "corrections";
    public string Category => "Project";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Learn from the architect's corrections (with consent): record, propose a versioned rule checked on past cases, promote, see which decision drove a suggestion, reverse it.";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, error) = ToolHelpers.RequireDocument(session);
        if (doc == null) return error!;
        return CorrectionActions.Execute(input, session, ProjectMemory.Shared, ModelIdentity.Resolve(doc, session).Key);
    }
}
