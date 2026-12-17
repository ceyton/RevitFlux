using System;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Memory;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Project;

/// <summary>
/// Notes about the open model that outlive the session: conventions, decisions, where things
/// are. Kept on this computer (~/.revitflux/projects), never in the model.
/// </summary>
[ToolSafety(false, false)]
public class ProjectNotesTool : ICortexTool
{
    public string Name => "project_notes";
    public string Category => "Project";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Notes about this model kept between sessions (conventions, decisions, where things are), plus its audit score history.";

    /// <summary>The memory the tools and the add-in share.</summary>
    public static ProjectMemory Memory
    {
        get => ProjectMemory.Shared;
        set => ProjectMemory.Shared = value;
    }

    /// <summary>The memory key of the open model (see <see cref="ProjectIdentityRegistry"/>):
    /// cloud and central GUIDs, else the path, checked against the model's origin so a copy or a
    /// reused path never inherits memory; a model never saved gets a session key.</summary>
    public static string KeyOf(Document doc, CortexSession session) => ModelIdentity.Resolve(doc, session).Key;

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, error) = ToolHelpers.RequireDocument(session);
        if (doc == null) return error!;
        var identity = ModelIdentity.Resolve(doc, session);
        var key = identity.Key;
        var action = (input["action"]?.ToString() ?? "list").ToLowerInvariant();
        try
        {
            switch (action)
            {
                case "add":
                {
                    var tags = input["tags"] is JArray a ? a.Select(t => t.ToString()) : null;
                    var note = Memory.Add(key, doc.Title, input["text"]?.ToString() ?? "", tags);
                    return ToolHelpers.OkLean(new { added = note.Id, notes = Memory.Load(key).Notes.Count });
                }
                case "remove":
                {
                    var id = input["id"]?.Value<int>() ?? 0;
                    return Memory.Remove(key, id)
                        ? ToolHelpers.OkLean(new { removed = id })
                        : CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"No note {id}.");
                }
                case "adopt":
                {
                    // Carries a copy's original memory over, on the architect's word only.
                    var from = input["from"]?.ToString();
                    if (string.IsNullOrEmpty(from)) from = Memory.Identities.Find(key)?.CopyOf;
                    var source = from == null ? null : Memory.Identities.Find(from);
                    if (source == null || from == key)
                        return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "Nothing to adopt: name the model (from: its key), or open a copy.");
                    if (!session.RequestConfirmation($"use the notes and rules of \"{source.Title}\" in this model", 1,
                            $"This model: {doc.Title}. Rules come over unapproved: they need approving again here.", critical: true))
                        return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Not adopted. Nothing changed.");
                    var count = Memory.Adopt(from!, key, source.Title);
                    return ToolHelpers.OkLean(new { adopted = count, from = source.Title });
                }
                case "list":
                {
                    var data = Memory.Load(key);
                    var notes = Memory.Find(key, input["query"]?.ToString());
                    var limit = Math.Max(1, input["limit"]?.Value<int>() ?? 30);
                    var audits = data.Audits.Skip(Math.Max(0, data.Audits.Count - 5)).ToList();
                    return ToolHelpers.OkLean(new
                    {
                        model = doc.Title,
                        kept = ProjectMemory.IsSessionKey(key) ? "until this model closes: it is not saved" : null,
                        identity = identity.Note,
                        copyOf = identity.CopyOfKey,
                        decisions = data.Decisions.Count(d => d.Status == DecisionStatus.Active) is var active and > 0 ? active : (int?)null,
                        notes = notes.Take(limit).Select(n => new { id = n.Id, text = n.Text, tags = n.Tags, at = n.At.ToString("yyyy-MM-dd") }).ToList(),
                        notesOmitted = notes.Count > limit ? notes.Count - limit : (int?)null,
                        audits = audits.Count > 0 ? audits.Select(r => new { at = r.At.ToString("yyyy-MM-dd HH:mm"), standard = r.Standard, score = r.Score, findings = r.Findings }).ToList() : null,
                        auditsOmitted = data.Audits.Count > audits.Count ? data.Audits.Count - audits.Count : (int?)null
                    });
                }
                default:
                    return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'. Use list, add, remove or adopt.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
        {
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, ex.Message);
        }
    }
}
