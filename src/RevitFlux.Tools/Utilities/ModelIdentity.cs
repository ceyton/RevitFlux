using System;
using Autodesk.Revit.DB;
using RevitFlux.Core.Memory;
using RevitFlux.Core.Session;

namespace RevitFlux.Tools.Utilities;

/// <summary>Reads what Revit knows about a document's identity and resolves its memory key.</summary>
public static class ModelIdentity
{
    public static ModelFacts FactsOf(Document doc, CortexSession session)
    {
        var facts = new ModelFacts
        {
            // The token of the open document; the active one is what tools work on.
            DocumentToken = session.DocumentToken ?? ("title:" + doc.Title),
            Title = doc.Title,
            Path = doc.PathName ?? "",
            IsWorkshared = doc.IsWorkshared,
        };
        try { facts.IsDetached = doc.IsDetached; } catch (Exception) { }
        try { if (doc.IsWorkshared) facts.CentralGuid = doc.WorksharingCentralGUID.ToString(); } catch (Exception) { }
        try
        {
            if (doc.IsModelInCloud)
            {
                var cloud = doc.GetCloudModelPath();
                facts.CloudProjectGuid = cloud.GetProjectGUID().ToString();
                facts.CloudModelGuid = cloud.GetModelGUID().ToString();
            }
        }
        catch (Exception) { }
#if REVIT2024_OR_GREATER
        try { facts.CreationGuid = doc.CreationGUID.ToString(); } catch (Exception) { }
#endif
        return facts;
    }

    /// <summary>The memory key of the open model. A first save moves the session memory to the
    /// new key; a copy starts empty (the resolution says what it looks like a copy of).</summary>
    public static IdentityResolution Resolve(Document doc, CortexSession session)
    {
        var memory = ProjectMemory.Shared;
        var resolution = memory.Identities.Resolve(FactsOf(doc, session), memory.Exists);
        if (resolution.Status == IdentityStatus.FirstSave && resolution.FromSessionKey != null)
            memory.MoveSession(resolution.FromSessionKey, resolution.Key, doc.Title);
        if (session.DocumentToken != null) FirstSave.Follow(session.DocumentToken, resolution.Key);
        return resolution;
    }
}
