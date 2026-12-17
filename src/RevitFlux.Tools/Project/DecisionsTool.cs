using Newtonsoft.Json.Linq;
using RevitFlux.Core.Memory;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Project;

/// <summary>The architect's rules and exceptions for the open model, kept on this computer.
/// Never changes the model.</summary>
[ToolSafety(true, false)]
public class DecisionsTool : ICortexTool
{
    public string Name => "decisions";
    public string Category => "Project";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "The architect's rules, exceptions and observed conventions for this model: record, approve, pin, forget, find what applies, conflicts.";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, error) = ToolHelpers.RequireDocument(session);
        if (doc == null) return error!;
        var identity = ModelIdentity.Resolve(doc, session);
        return DecisionActions.Execute(input, session, ProjectMemory.Shared, identity.Key, doc.Title);
    }
}
