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

    public static ProjectMemory Memory { get; set; } = ProjectMemory.Default();

    /// <summary>The memory key of a model: central GUID when workshared, else its path. A model never saved
    /// gets a session key (memory only): its title alone would join every new "Project1".</summary>
    public static string KeyOf(Document doc)
    {
        string identity;
        if (doc.IsWorkshared) identity = "central:" + doc.WorksharingCentralGUID;
        else if (!string.IsNullOrEmpty(doc.PathName)) identity = "path:" + doc.PathName.ToLowerInvariant();
        else return ProjectMemory.SessionPrefix + ProjectMemory.Key("unsaved:" + doc.Title, doc.Title);
        return ProjectMemory.Key(identity, doc.Title);
    }

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, error) = ToolHelpers.RequireDocument(session);
        if (doc == null) return error!;
        var key = KeyOf(doc);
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
                case "list":
                {
                    var data = Memory.Load(key);
                    var notes = Memory.Find(key, input["query"]?.ToString());
                    var limit = Math.Max(1, input["limit"]?.Value<int>() ?? 30);
                    var audits = data.Audits.Skip(Math.Max(0, data.Audits.Count - 5)).ToList();
                    return ToolHelpers.OkLean(new
                    {
                        model = doc.Title,
                        kept = ProjectMemory.IsSessionKey(key) ? "until Revit closes: the model is not saved" : null,
                        notes = notes.Take(limit).Select(n => new { id = n.Id, text = n.Text, tags = n.Tags, at = n.At.ToString("yyyy-MM-dd") }).ToList(),
                        notesOmitted = notes.Count > limit ? notes.Count - limit : (int?)null,
                        audits = audits.Count > 0 ? audits.Select(r => new { at = r.At.ToString("yyyy-MM-dd HH:mm"), standard = r.Standard, score = r.Score, findings = r.Findings }).ToList() : null,
                        auditsOmitted = data.Audits.Count > audits.Count ? data.Audits.Count - audits.Count : (int?)null
                    });
                }
                default:
                    return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'. Use list, add or remove.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
        {
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, ex.Message);
        }
    }
}
