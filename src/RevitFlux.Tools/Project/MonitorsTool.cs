using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Monitors;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Project;

/// <summary>
/// Opt-in coordination monitors for a scope the architect approved: undocumented doors, changed
/// room boundaries, broken tags, sheet layout drift, view-template exceptions, openings against
/// linked structure. A run groups findings by root cause into issues (one issue, its views and
/// sheets, evidence, confidence, the smallest repair) and folds them into the model's issue
/// book: locate, defer, resolve, except (until its assumptions change). Never repairs anything.
/// </summary>
[ToolSafety(true, false)]
public class MonitorsTool : ICortexTool
{
    public string Name => "monitors";
    public string Category => "Project";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Opt-in coordination monitors: enable for a scope, run, then one issue per root cause with views, sheets, evidence and the smallest repair; locate, defer, resolve, except.";

    private const double Mm = 304.8;
    private static readonly IssueStore Store = new IssueStore();

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, error) = ToolHelpers.RequireDocument(session);
        if (doc == null) return error!;
        var model = ModelIdentity.Resolve(doc, session).Key;
        var action = (input["action"]?.ToString() ?? "list").Trim().ToLowerInvariant();
        try
        {
            switch (action)
            {
                case "kinds":
                    return CortexResult<object>.Ok(new JObject { ["kinds"] = new JArray(MonitorKinds.All.Select(k => $"{k}: {MonitorKinds.Describe(k)}")) });
                case "list": return List(model);
                case "enable": return Enable(doc, input, session, model);
                case "disable":
                    var kind = input["kind"]?.ToString() ?? "";
                    var removed = 0;
                    Store.Update(model, b => removed = b.Monitors.RemoveAll(m => m.Kind == kind));
                    return removed > 0 ? CortexResult<object>.Ok(new JObject { ["disabled"] = kind })
                        : CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, $"'{kind}' is not enabled.");
                case "run": return Run(doc, input, model);
                case "issue":
                case "explain": return WithIssue(model, input, issue => CortexResult<object>.Ok(Detail(issue)));
                case "locate": return WithIssue(model, input, issue => Locate(doc, issue));
                case "defer":
                    var days = Math.Max(1, Math.Min(90, input["days"]?.Value<int?>() ?? 7));
                    return Change(model, input, i => { i.State = IssueState.Deferred; i.DeferredUntil = DateTime.Now.AddDays(days); }, $"deferred {days} days");
                case "resolve":
                    // A resolved change becomes the new baseline: the same state is not reported again.
                    return Change(model, input, i => i.State = IssueState.Resolved, "resolved", (book, issue) => Rebase(doc, book, issue));
                case "except": return Except(doc, input, session, model);
                default:
                    return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'. Use kinds | list | enable | disable | run | issue | locate | defer | resolve | except.");
            }
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"monitors {action} failed: {ex.Message}");
        }
    }

    // ---------- enable / list ----------

    private static CortexResult<object> Enable(Document doc, JObject input, CortexSession session, string model)
    {
        var kind = input["kind"]?.ToString() ?? "";
        if (!MonitorKinds.All.Contains(kind))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"kind must be one of: {string.Join(", ", MonitorKinds.All)}.");
        var scope = new MonitorScope
        {
            Levels = (input["levels"] as JArray)?.Select(t => t.ToString()).ToList(),
            Sheets = (input["sheets"] as JArray)?.Select(t => t.ToString()).ToList()
        };
        var unknownLevels = scope.Levels?.Where(l => !new FilteredElementCollector(doc).OfClass(typeof(Level)).Any(x => string.Equals(x.Name, l, StringComparison.OrdinalIgnoreCase))).ToList();
        if (unknownLevels?.Count > 0) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"No level named {string.Join(", ", unknownLevels)}.");
        // Monitoring is opt-in per scope: the architect agrees in Revit.
        if (!session.RequestConfirmation($"watch {kind.Replace('_', ' ')}", 1, $"{MonitorKinds.Describe(kind)}, in {scope}. Runs only when asked; repairs nothing.", critical: true))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Not enabled.");
        var def = new MonitorDef { Kind = kind, Scope = scope, Since = DateTime.Now, Baseline = Baseline(doc, kind, scope) };
        Store.Update(model, b => { b.Monitors.RemoveAll(m => m.Kind == kind); b.Monitors.Add(def); });
        var o = new JObject { ["enabled"] = kind, ["scope"] = scope.ToString() };
        if (def.Baseline.Count > 0) o["baseline"] = $"{def.Baseline.Count} item(s) recorded as they are now";
        return CortexResult<object>.Ok(o);
    }

    private static CortexResult<object> List(string model)
    {
        var book = Store.Load(model);
        var o = new JObject
        {
            ["monitors"] = new JArray(book.Monitors.Select(m => $"{m.Kind} ({m.Scope}) since {m.Since:yyyy-MM-dd HH:mm}")),
            ["issues"] = JObject.FromObject(book.Issues.Values.GroupBy(i => i.State).ToDictionary(g => g.Key.ToString().ToLowerInvariant(), g => g.Count()))
        };
        if (book.Monitors.Count == 0) o["next"] = "Nothing is watched. enable a kind for a scope (kinds lists them).";
        return CortexResult<object>.Ok(o);
    }

    // ---------- run ----------

    private static CortexResult<object> Run(Document doc, JObject input, string model)
    {
        var book = Store.Load(model);
        var only = (input["kinds"] as JArray)?.Select(t => t.ToString()).ToList();
        var monitors = book.Monitors.Where(m => only == null || only.Contains(m.Kind)).ToList();
        if (monitors.Count == 0) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No monitor is enabled for this model: enable one first (kinds lists them).");
        var ctx = new Ctx(doc);
        var findings = new List<Finding>();
        var timings = new JObject();
        foreach (var m in monitors)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            findings.AddRange(m.Kind switch
            {
                MonitorKinds.UndocumentedDoors => UndocumentedDoors(ctx, m),
                MonitorKinds.RoomBoundaries => RoomBoundaries(ctx, m),
                MonitorKinds.BrokenTags => BrokenTags(ctx, m),
                MonitorKinds.SheetDrift => SheetDrift(ctx, m),
                MonitorKinds.TemplateExceptions => TemplateExceptions(ctx, m),
                MonitorKinds.LinkOpenings => LinkOpenings(ctx, m),
                _ => new List<Finding>()
            });
            timings[m.Kind] = watch.ElapsedMilliseconds;
        }
        var now = DateTime.Now;
        var issues = IssueBook.Group(findings, now);
        RunSummary summary = null!;
        book = Store.Update(model, b => summary = b.Merge(issues, monitors.Select(m => m.Kind), now, uid => Fingerprint.Of(doc, uid)));
        var open = book.Issues.Values.Where(i => i.State == IssueState.Open).OrderBy(i => i.Kind, StringComparer.Ordinal).ThenByDescending(i => i.Elements.Count).ToList();
        var take = Math.Max(1, Math.Min(100, input["take"]?.Value<int?>() ?? 30));
        var body = new JObject
        {
            ["ran"] = new JArray(monitors.Select(m => m.Kind)),
            ["findings"] = findings.Count,
            ["new"] = summary.New.Count, ["reopened"] = summary.Reopened.Count, ["resolved"] = summary.Resolved.Count,
            ["open"] = open.Count,
            ["issues"] = new JArray(open.Take(take).Select(Row)),
            ["ms"] = timings
        };
        if (open.Count > take) body["omitted"] = open.Count - take;
        var quiet = book.Issues.Values.Count(i => i.State is IssueState.Deferred or IssueState.Excepted);
        if (quiet > 0) body["quiet"] = $"{quiet} deferred or excepted";
        return CortexResult<object>.Ok(body);
    }

    private static JObject Row(Issue i)
    {
        var o = new JObject { ["id"] = i.Id, ["kind"] = i.Kind, ["text"] = i.Text, ["elements"] = i.Elements.Count, ["confidence"] = i.Confidence };
        if (i.Views.Count > 0) o["views"] = string.Join(", ", i.Views.Take(3)) + (i.Views.Count > 3 ? $" +{i.Views.Count - 3}" : "");
        if (i.Sheets.Count > 0) o["sheets"] = string.Join(", ", i.Sheets.Take(5)) + (i.Sheets.Count > 5 ? $" +{i.Sheets.Count - 5}" : "");
        o["repair"] = i.Repair;
        if (i.Note != null) o["note"] = i.Note;
        return o;
    }

    private static JObject Detail(Issue i)
    {
        var o = Row(i);
        o["state"] = i.State.ToString().ToLowerInvariant();
        o["cause"] = i.Cause;
        o["evidence"] = new JArray(i.Evidence);
        o["ids"] = new JArray(i.ElementIds.Take(100));
        if (i.ElementIds.Count > 100) o["idsOmitted"] = i.ElementIds.Count - 100;
        o["views"] = new JArray(i.Views);
        o["sheets"] = new JArray(i.Sheets);
        o["firstSeen"] = i.FirstSeen.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        if (i.DeferredUntil != null) o["deferredUntil"] = i.DeferredUntil.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (i.Exception != null) o["exception"] = $"{i.Exception.Reason} (holds while {i.Exception.Assumptions.Count} element(s) stay as they are)";
        o["confidenceMeans"] = i.Confidence switch
        {
            "verified" => "read from stored references",
            "geometric" => "computed from bounding boxes: check it in the model",
            _ => "inferred from naming or siblings: a judgement, not a fact"
        };
        return o;
    }

    // ---------- issue actions ----------

    private static CortexResult<object> WithIssue(string model, JObject input, Func<Issue, CortexResult<object>> then)
    {
        var id = input["id"]?.ToString() ?? "";
        var book = Store.Load(model);
        return book.Issues.TryGetValue(id, out var issue) ? then(issue)
            : CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, $"No issue '{id}': run lists the open ones.");
    }

    private static CortexResult<object> Change(string model, JObject input, Action<Issue> change, string what, Action<IssueBook, Issue>? also = null)
    {
        var id = input["id"]?.ToString() ?? "";
        var found = false;
        Store.Update(model, b =>
        {
            if (!b.Issues.TryGetValue(id, out var issue)) return;
            found = true;
            change(issue);
            issue.Note = null;
            also?.Invoke(b, issue);
        });
        return found ? CortexResult<object>.Ok(new JObject { ["id"] = id, ["state"] = what })
            : CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, $"No issue '{id}'.");
    }

    private static CortexResult<object> Except(Document doc, JObject input, CortexSession session, string model) => WithIssue(model, input, issue =>
    {
        var reason = input["reason"]?.ToString();
        if (string.IsNullOrWhiteSpace(reason)) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "reason is required: why this is acceptable.");
        if (!session.RequestConfirmation("accept an exception", 1, $"{issue.Text}: '{reason}'. It reopens if any of its {issue.Elements.Count} element(s) change."))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Not accepted.");
        var assumptions = issue.Elements.ToDictionary(uid => uid, uid => Fingerprint.Of(doc, uid) ?? "");
        return Change(model, input, i =>
        {
            i.State = IssueState.Excepted;
            i.Exception = new IssueException { Reason = reason!, At = DateTime.Now, Assumptions = assumptions };
        }, "excepted until one of its elements changes");
    });

    private static CortexResult<object> Locate(Document doc, Issue issue)
    {
        var ids = issue.ElementIds.Select(ToolHelpers.ToElementId).Where(id => doc.GetElement(id) != null).ToList();
        if (ids.Count == 0) return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, "None of its elements exist any more: run again.");
        var ui = new Autodesk.Revit.UI.UIDocument(doc);
        ui.Selection.SetElementIds(ids);
        var shown = true;
        try { ui.ShowElements(ids); } catch (Exception) { shown = false; }
        return CortexResult<object>.Ok(new JObject { ["selected"] = ids.Count, ["shown"] = shown, ["views"] = new JArray(issue.Views.Take(5)) });
    }

    /// <summary>Resolving a drift or boundary issue accepts the model as it is now for those elements.</summary>
    private static void Rebase(Document doc, IssueBook book, Issue issue)
    {
        var monitor = book.Monitors.FirstOrDefault(m => m.Kind == issue.Kind);
        if (monitor == null) return;
        var now = Baseline(doc, issue.Kind, monitor.Scope);
        foreach (var uid in issue.Elements)
            if (now.TryGetValue(uid, out var v)) monitor.Baseline[uid] = v; else monitor.Baseline.Remove(uid);
        if (issue.Kind == MonitorKinds.LinkOpenings) foreach (var p in now.Where(p => p.Key.StartsWith("link:", StringComparison.Ordinal))) monitor.Baseline[p.Key] = p.Value;
    }

    // ---------- checks ----------

    /// <summary>What every check needs, read once per run.</summary>
    private sealed class Ctx
    {
        public Ctx(Document doc)
        {
            Doc = doc;
            Views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).ToList();
            foreach (var vp in new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>())
                if (doc.GetElement(vp.SheetId) is ViewSheet s)
                {
                    var key = ToolHelpers.GetElementIdValue(vp.ViewId);
                    if (!SheetsOf.TryGetValue(key, out var list)) SheetsOf[key] = list = new List<string>();
                    list.Add(s.SheetNumber);
                }
        }
        public Document Doc { get; }
        public List<View> Views { get; }
        public Dictionary<long, List<string>> SheetsOf { get; } = new Dictionary<long, List<string>>();
        public List<string> Sheets(View v) => SheetsOf.TryGetValue(ToolHelpers.GetElementIdValue(v.Id), out var s) ? s : new List<string>();

        /// <summary>The plan that documents a level: the floor plan on a sheet first, else any floor plan.</summary>
        public ViewPlan? MainPlan(ElementId levelId) => Views.OfType<ViewPlan>()
            .Where(v => v.ViewType == ViewType.FloorPlan && v.GenLevel != null && v.GenLevel.Id == levelId)
            .OrderByDescending(v => Sheets(v).Count > 0).ThenBy(v => v.Name, StringComparer.Ordinal).FirstOrDefault();

        private HashSet<long>? _tagged;
        public HashSet<long> Tagged => _tagged ??= new HashSet<long>(new FilteredElementCollector(Doc).OfClass(typeof(IndependentTag)).Cast<IndependentTag>()
            .SelectMany(t => t.GetTaggedLocalElementIds()).Select(ToolHelpers.GetElementIdValue));
    }

    private static string LevelName(Document doc, Element e) => (doc.GetElement(e.LevelId) as Level)?.Name ?? "";

    private static List<Finding> UndocumentedDoors(Ctx ctx, MonitorDef m)
    {
        var doc = ctx.Doc;
        var result = new List<Finding>();
        var doorTagCount = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_DoorTags).WhereElementIsNotElementType()
            .GroupBy(t => ToolHelpers.GetElementIdValue(t.OwnerViewId)).ToDictionary(g => g.Key, g => g.Count());
        foreach (var door in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Doors).WhereElementIsNotElementType().OfType<FamilyInstance>())
        {
            var level = LevelName(doc, door);
            if (!m.Scope.HasLevel(level) || ctx.Tagged.Contains(ToolHelpers.GetElementIdValue(door.Id))) continue;
            var plan = ctx.MainPlan(door.LevelId);
            if (plan == null)
            {
                result.Add(new Finding
                {
                    Kind = m.Kind, Cause = "no plan:" + level, CauseText = $"level {level} has no floor plan to document its doors",
                    Element = door.UniqueId, ElementId = ToolHelpers.GetElementIdValue(door.Id), Evidence = $"door {ToolHelpers.GetElementIdValue(door.Id)} on {level}: no floor plan of that level",
                    Repair = $"create a floor plan of {level}, then tag its doors"
                });
                continue;
            }
            var tags = doorTagCount.TryGetValue(ToolHelpers.GetElementIdValue(plan.Id), out var n) ? n : 0;
            result.Add(new Finding
            {
                Kind = m.Kind, Cause = "untagged in:" + plan.UniqueId,
                CauseText = tags == 0 ? $"'{plan.Name}' has no door tags at all" : $"doors untagged in '{plan.Name}'",
                Element = door.UniqueId, ElementId = ToolHelpers.GetElementIdValue(door.Id), Views = { plan.Name }, Sheets = ctx.Sheets(plan),
                Evidence = $"door {ToolHelpers.GetElementIdValue(door.Id)} ({door.Symbol?.Name}): no tag references it in any view",
                Repair = tags == 0 ? $"tag_elements category Doors in view {ToolHelpers.GetElementIdValue(plan.Id)}"
                    : $"tag_elements exampleTagId (one of the {tags} door tags in '{plan.Name}') viewId {ToolHelpers.GetElementIdValue(plan.Id)}: tags only the untagged doors, like the example"
            });
        }
        return result;
    }

    private static Dictionary<string, string> Baseline(Document doc, string kind, MonitorScope scope)
    {
        var map = new Dictionary<string, string>();
        switch (kind)
        {
            case MonitorKinds.RoomBoundaries:
                foreach (var room in Rooms(doc, scope)) map[room.UniqueId] = RoomDigest(room);
                break;
            case MonitorKinds.SheetDrift:
                foreach (var vp in Viewports(doc, scope)) map[vp.UniqueId] = BoxText(vp);
                break;
            case MonitorKinds.LinkOpenings:
                foreach (var li in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
                    if (li.GetLinkDocument() is Document ld) map["link:" + li.UniqueId] = LinkState(ld, li);
                break;
        }
        return map;
    }

    private static IEnumerable<Room> Rooms(Document doc, MonitorScope scope) =>
        new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>()
            .Where(r => r.Area > 0 && scope.HasLevel(r.Level?.Name));

    private static string RoomDigest(Room room)
    {
        var parts = new List<string>();
        foreach (var loop in room.GetBoundarySegments(new SpatialElementBoundaryOptions()) ?? new List<IList<BoundarySegment>>())
            foreach (var seg in loop)
            {
                var p = seg.GetCurve().GetEndPoint(0);
                parts.Add(string.Format(CultureInfo.InvariantCulture, "{0:0}/{1:0}", Math.Round(p.X * Mm / 5) * 5, Math.Round(p.Y * Mm / 5) * 5));
            }
        return Fingerprint.Hash(string.Join(";", parts) + "|" + Math.Round(room.Area * Mm * Mm / 1e4));
    }

    private static List<Finding> RoomBoundaries(Ctx ctx, MonitorDef m)
    {
        var result = new List<Finding>();
        foreach (var room in Rooms(ctx.Doc, m.Scope))
        {
            if (!m.Baseline.TryGetValue(room.UniqueId, out var before) || before == RoomDigest(room)) continue;
            var plan = room.Level == null ? null : ctx.MainPlan(room.Level.Id);
            result.Add(new Finding
            {
                Kind = m.Kind, Cause = "room:" + room.UniqueId, CauseText = $"room {room.Number} {room.Name}: boundary changed",
                Element = room.UniqueId, ElementId = ToolHelpers.GetElementIdValue(room.Id),
                Views = plan == null ? new List<string>() : new List<string> { plan.Name }, Sheets = plan == null ? new List<string>() : ctx.Sheets(plan),
                Evidence = $"room {room.Number}: boundary differs from the one recorded {m.Since:yyyy-MM-dd}", Confidence = "verified",
                Repair = "review its drawings (drawing_package review if it has a package); resolve accepts the new boundary"
            });
        }
        foreach (var gone in m.Baseline.Keys.Where(k => ctx.Doc.GetElement(k) == null).Take(200))
            result.Add(new Finding { Kind = m.Kind, Cause = "room:" + gone, CauseText = "a watched room was deleted or unplaced", Element = gone, Evidence = $"room {gone} no longer exists", Repair = "resolve if intended" });
        return result;
    }

    private static List<Finding> BrokenTags(Ctx ctx, MonitorDef m)
    {
        var result = new List<Finding>();
        foreach (var tag in new FilteredElementCollector(ctx.Doc).OfClass(typeof(IndependentTag)).Cast<IndependentTag>())
        {
            if (ctx.Doc.GetElement(tag.OwnerViewId) is not View view) continue;
            var level = (view as ViewPlan)?.GenLevel?.Name;
            if (m.Scope.Levels?.Count > 0 && !m.Scope.HasLevel(level)) continue;
            string? problem = null;
            if (tag.GetTaggedLocalElementIds().Count == 0 && !tag.GetTaggedReferences().Any())
                problem = "tags nothing (its element was deleted)";
            else
            {
                string text;
                try { text = tag.TagText; } catch (Exception) { text = "?"; }
                if (string.IsNullOrWhiteSpace(text)) problem = "shows no text (the parameter it reads is empty)";
            }
            if (problem == null) continue;
            var orphan = problem.StartsWith("tags nothing", StringComparison.Ordinal);
            result.Add(new Finding
            {
                Kind = m.Kind, Cause = (orphan ? "orphans in:" : "empty in:") + view.UniqueId,
                CauseText = orphan ? $"tags of deleted elements in '{view.Name}'" : $"empty tags in '{view.Name}'",
                Element = tag.UniqueId, ElementId = ToolHelpers.GetElementIdValue(tag.Id), Views = { view.Name }, Sheets = ctx.Sheets(view),
                Evidence = $"tag {ToolHelpers.GetElementIdValue(tag.Id)} {problem}",
                Repair = orphan ? "delete_element the orphan tags (dryRun first)" : "fill the parameter the tag shows (Mark, Type Mark...) on the tagged elements"
            });
        }
        return result;
    }

    private static IEnumerable<Viewport> Viewports(Document doc, MonitorScope scope) =>
        new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>()
            .Where(vp => doc.GetElement(vp.SheetId) is ViewSheet s && scope.HasSheet(s.SheetNumber));

    private static string BoxText(Viewport vp)
    {
        var c = vp.GetBoxCenter();
        return string.Format(CultureInfo.InvariantCulture, "{0:0.0},{1:0.0}", c.X * Mm, c.Y * Mm);
    }

    private static List<Finding> SheetDrift(Ctx ctx, MonitorDef m)
    {
        var result = new List<Finding>();
        foreach (var vp in Viewports(ctx.Doc, m.Scope))
        {
            if (!m.Baseline.TryGetValue(vp.UniqueId, out var before)) continue;
            var now = BoxText(vp);
            var a = before.Split(','); var b = now.Split(',');
            var dx = double.Parse(b[0], CultureInfo.InvariantCulture) - double.Parse(a[0], CultureInfo.InvariantCulture);
            var dy = double.Parse(b[1], CultureInfo.InvariantCulture) - double.Parse(a[1], CultureInfo.InvariantCulture);
            if (Math.Sqrt(dx * dx + dy * dy) < 1) continue;
            var sheet = (ViewSheet)ctx.Doc.GetElement(vp.SheetId);
            var view = ctx.Doc.GetElement(vp.ViewId) as View;
            result.Add(new Finding
            {
                Kind = m.Kind, Cause = "sheet:" + sheet.UniqueId, CauseText = $"viewports moved on {sheet.SheetNumber}",
                Element = vp.UniqueId, ElementId = ToolHelpers.GetElementIdValue(vp.Id), Views = view == null ? new List<string>() : new List<string> { view.Name }, Sheets = { sheet.SheetNumber },
                Evidence = string.Format(CultureInfo.InvariantCulture, "'{0}' moved {1:0.#} mm, {2:0.#} mm (centre was {3})", view?.Name, dx, dy, before),
                Confidence = "verified", Repair = $"move it back to ({before}) mm on the sheet, or resolve to accept the new layout"
            });
        }
        return result;
    }

    private static List<Finding> TemplateExceptions(Ctx ctx, MonitorDef m)
    {
        var result = new List<Finding>();
        // Siblings: views of the same type and view family type. The template most of them use is the convention.
        foreach (var group in ctx.Views
                     .Where(v => v.ViewType is ViewType.FloorPlan or ViewType.CeilingPlan or ViewType.Section or ViewType.Elevation)
                     .GroupBy(v => (v.ViewType, ToolHelpers.GetElementIdValue(v.GetTypeId()))))
        {
            var views = group.ToList();
            var usage = views.Where(v => v.ViewTemplateId != ElementId.InvalidElementId).GroupBy(v => v.ViewTemplateId).OrderByDescending(g => g.Count()).FirstOrDefault();
            if (usage == null || usage.Count() < 3 || usage.Count() < 0.7 * views.Count) continue;
            var template = ctx.Doc.GetElement(usage.Key)?.Name ?? "?";
            foreach (var v in views.Where(v => v.ViewTemplateId != usage.Key))
            {
                var level = (v as ViewPlan)?.GenLevel?.Name;
                if (m.Scope.Levels?.Count > 0 && !m.Scope.HasLevel(level)) continue;
                var sheets = ctx.Sheets(v);
                if (m.Scope.Sheets?.Count > 0 && !sheets.Any(m.Scope.HasSheet)) continue;
                var other = v.ViewTemplateId == ElementId.InvalidElementId ? "no template" : $"template '{ctx.Doc.GetElement(v.ViewTemplateId)?.Name}'";
                result.Add(new Finding
                {
                    Kind = m.Kind, Cause = $"template:{template}:{group.Key.ViewType}", CauseText = $"{group.Key.ViewType} views not on '{template}' (used by {usage.Count()} of {views.Count})",
                    Element = v.UniqueId, ElementId = ToolHelpers.GetElementIdValue(v.Id), Views = { v.Name }, Sheets = sheets,
                    Evidence = $"'{v.Name}' has {other}", Confidence = "possible",
                    Repair = $"apply_view_template '{template}' to the views that should follow it; except the ones that differ on purpose"
                });
            }
        }
        return result;
    }

    private static string LinkState(Document ld, RevitLinkInstance li)
    {
        var count = new FilteredElementCollector(ld).WhereElementIsNotElementType().GetElementCount();
        var t = li.GetTotalTransform();
        return Fingerprint.Hash(string.Format(CultureInfo.InvariantCulture, "{0}|{1:0}|{2:0}|{3:0.###}", count, t.Origin.X * Mm, t.Origin.Y * Mm, t.BasisX.X));
    }

    private static List<Finding> LinkOpenings(Ctx ctx, MonitorDef m)
    {
        var doc = ctx.Doc;
        var result = new List<Finding>();
        var openings = new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(new[] { BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows }))
            .WhereElementIsNotElementType().Where(e => m.Scope.HasLevel(LevelName(doc, e)))
            .Select(e => (e, box: e.get_BoundingBox(null))).Where(x => x.box != null).ToList();
        if (openings.Count == 0) return result;
        const double cell = 5000 / Mm;
        foreach (var li in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
        {
            if (li.GetLinkDocument() is not Document ld) continue;
            var t = li.GetTotalTransform();
            var changed = m.Baseline.TryGetValue("link:" + li.UniqueId, out var was) && was != LinkState(ld, li);
            // Structure in the link, bucketed by 5 m cells of host plan coordinates.
            var buckets = new Dictionary<(int, int), List<(Element s, XYZ min, XYZ max)>>();
            foreach (var s in new FilteredElementCollector(ld).WherePasses(new ElementMulticategoryFilter(new[] { BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_StructuralFraming }))
                         .WhereElementIsNotElementType())
            {
                var b = s.get_BoundingBox(null);
                if (b == null) continue;
                var corners = new[] { b.Min, b.Max, new XYZ(b.Min.X, b.Max.Y, b.Min.Z), new XYZ(b.Max.X, b.Min.Y, b.Max.Z) }.Select(t.OfPoint).ToList();
                var min = new XYZ(corners.Min(p => p.X), corners.Min(p => p.Y), corners.Min(p => p.Z));
                var max = new XYZ(corners.Max(p => p.X), corners.Max(p => p.Y), corners.Max(p => p.Z));
                for (var i = (int)Math.Floor(min.X / cell); i <= (int)Math.Floor(max.X / cell); i++)
                    for (var j = (int)Math.Floor(min.Y / cell); j <= (int)Math.Floor(max.Y / cell); j++)
                    {
                        if (!buckets.TryGetValue((i, j), out var list)) buckets[(i, j)] = list = new List<(Element, XYZ, XYZ)>();
                        list.Add((s, min, max));
                    }
            }
            foreach (var (e, box) in openings)
            {
                var key = ((int)Math.Floor((box.Min.X + box.Max.X) / 2 / cell), (int)Math.Floor((box.Min.Y + box.Max.Y) / 2 / cell));
                if (!buckets.TryGetValue(key, out var near)) continue;
                var hit = near.FirstOrDefault(s => box.Min.X < s.max.X && s.min.X < box.Max.X && box.Min.Y < s.max.Y && s.min.Y < box.Max.Y && box.Min.Z < s.max.Z && s.min.Z < box.Max.Z);
                if (hit.s == null) continue;
                result.Add(new Finding
                {
                    Kind = m.Kind, Cause = "link:" + li.UniqueId,
                    CauseText = $"openings clash with structure in {ld.Title}" + (changed ? " (the link changed since the monitor started)" : ""),
                    Element = e.UniqueId, ElementId = ToolHelpers.GetElementIdValue(e.Id), Confidence = "geometric",
                    Evidence = $"{e.Category?.Name} {ToolHelpers.GetElementIdValue(e.Id)} overlaps {hit.s.Category?.Name} {ToolHelpers.GetElementIdValue(hit.s.Id)} in {ld.Title} (bounding boxes)",
                    Repair = "check each opening against the structure (probe_geometry relations or a section); move the opening or ask the engineer"
                });
            }
        }
        return result;
    }
}
