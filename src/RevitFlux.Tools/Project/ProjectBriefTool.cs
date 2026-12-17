using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;
using RevitFlux.Core.Index;
using RevitFlux.Core.Memory;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Index;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Project;

/// <summary>
/// The first call on a model: where the architect is (view, level, phase, selection, units,
/// links, warnings), what RevitFlux remembers (rules, notes, last audit) and what changed since
/// the last verified work, with ids to select. About 4 KiB. Reads the model only; remembers the
/// link placements it saw so the next brief can say which links moved.
/// </summary>
[ToolSafety(true, false)]
public class ProjectBriefTool : ICortexTool
{
    public string Name => "project_brief";
    public string Category => "Project";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Start here on a model: where you are, what is remembered (rules, notes), what changed since the last verified work.";

    /// <summary>Most elements compared across all runs in one brief.</summary>
    public const int CompareBudget = 4000;

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, error) = ToolHelpers.RequireDocument(session);
        if (doc == null) return error!;
        var identity = ModelIdentity.Resolve(doc, session);
        var memory = ProjectMemory.Shared;
        var data = memory.Load(identity.Key, out var problem);
        var b = new BriefInputs { Title = doc.Title, Identity = identity, Memory = data };
        if (problem != null) b.NotRead.Add("memory: " + problem);

        ReadView(doc, b);
        try { b.Selected = new UIDocument(doc).Selection.GetElementIds().Count; } catch (Exception) { b.NotRead.Add("selection"); }
        try { b.Units = Units(doc); } catch (Exception) { b.NotRead.Add("units"); }
        ReadLinks(doc, b);
        try
        {
            var warnings = doc.GetWarnings();
            b.Warnings = warnings.Count;
            b.WarningGroups = warnings.GroupBy(w => w.GetDescriptionText()).Select(g => (g.Key, g.Count())).ToList();
        }
        catch (Exception) { b.NotRead.Add("warnings"); }

        // What changed since each verified run, within one budget for the whole brief.
        var budget = CompareBudget;
        foreach (var run in data.Runs.OrderByDescending(r => r.At))
        {
            var changes = VerifiedRunLog.Compare(run, uid => Fingerprint.Of(doc, uid), budget);
            budget -= run.Inputs.Count + run.Outputs.Count - changes.NotChecked;
            b.Runs.Add(changes);
        }
        b.IdOf = uid => doc.GetElement(uid) is { } e ? ToolHelpers.GetElementIdValue(e) : (long?)null;
        AddDependentWork(doc, session, b);
        b.UnresolvedWrites = session.Journal?.Unresolved().Count ?? 0;
        try { b.Workflows = new GraphStore().List().OrderByDescending(g => g.ModifiedUtc).Select(g => g.Name).ToList(); }
        catch (Exception) { b.NotRead.Add("saved workflows"); }

        b.Revision = session.ModelRevision;
        var brief = ProjectBrief.Build(b);

        // Remember the link placements seen now: the next brief compares with these.
        try
        {
            var seen = b.Links.ToDictionary(l => l.UniqueId, l => l.Placement);
            if (seen.Count > 0 || data.Links.Count > 0)
                memory.Update(identity.Key, d => { d.Title = doc.Title; d.Links = seen; d.LastBrief = DateTime.Now; });
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            brief["notRemembered"] = ex.Message;
        }
        return CortexResult<object>.Ok(brief);
    }

    /// <summary>
    /// For runs whose inputs changed: which of their outputs depend on the change, with evidence
    /// paths from the model index. The index is built here only when needed (a short budget; the
    /// rest continues while Revit is idle) and the brief says when it is not complete.
    /// </summary>
    private static void AddDependentWork(Document doc, CortexSession session, BriefInputs b)
    {
        var token = session.DocumentToken;
        if (string.IsNullOrEmpty(token)) return;
        var registry = ModelIndexRegistry.Shared;
        var index = registry.Find(token!);
        var needed = b.Runs.Any(r => r.ChangedInputs.Count > 0);
        if (index == null && !needed) return;
        try
        {
            index = registry.Ensure(token!, new RevitIndexReader(doc), TimeSpan.FromMilliseconds(index == null ? FirstBuildMs : RefreshMs));
        }
        catch (Exception)
        {
            b.NotRead.Add("model index");
            return;
        }
        var status = new JObject { ["elements"] = index.Count, ["complete"] = index.Complete };
        if (!index.Complete) status["note"] = "still reading the model: dependent work may be missing; ask again shortly";
        b.Index = status;
        foreach (var r in b.Runs.Where(r => r.ChangedInputs.Count > 0))
            b.Affected[r.Run.Id] = ProjectBrief.DependentWork(index, r, out _);
    }

    /// <summary>Time for a first index build inside the brief; the rest goes on in idle slices.</summary>
    public const int FirstBuildMs = 1500;
    public const int RefreshMs = 300;

    private static void ReadView(Document doc, BriefInputs b)
    {
        try
        {
            var view = doc.ActiveView;
            if (view == null) return;
            b.ViewName = view.Name;
            b.ViewType = view.ViewType.ToString();
            try { if (view.ViewType != ViewType.ThreeD && view.Scale > 0) b.Scale = view.Scale; } catch (Exception) { }
            try { b.Level = view.GenLevel?.Name; } catch (Exception) { }
            try
            {
                var phaseId = view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId();
                if (phaseId != null && phaseId != ElementId.InvalidElementId) b.Phase = doc.GetElement(phaseId)?.Name;
            }
            catch (Exception) { }
        }
        catch (Exception) { b.NotRead.Add("view"); }
    }

    private static string Units(Document doc)
    {
        var length = doc.GetUnits().GetFormatOptions(SpecTypeId.Length);
        return LabelUtils.GetLabelForUnit(length.GetUnitTypeId());
    }

    private static void ReadLinks(Document doc, BriefInputs b)
    {
        try
        {
            foreach (var link in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
            {
                b.Links.Add(new BriefLink
                {
                    Name = link.Name,
                    UniqueId = link.UniqueId,
                    Loaded = link.GetLinkDocument() != null,
                    Placement = Fingerprint.Of(link)
                });
            }
        }
        catch (Exception) { b.NotRead.Add("links"); }
    }
}
