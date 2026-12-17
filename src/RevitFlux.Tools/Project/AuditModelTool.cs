using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Standards;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Project;

/// <summary>
/// Checks the model against an office standard (JSON rules in ~/.revitflux/standards) and fixes
/// what the rules know how to fix. Reads only what the chosen rules need. Fixes preview by
/// default, ask before changing, run in one transaction, and skip elements another user owns.
/// </summary>
[ToolSafety(false, false)]
public class AuditModelTool : ICortexTool
{
    public string Name => "audit_model";
    public string Category => "Project";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Audit the model against an office standard (naming, required parameters, values, templates, limits); fix, learn a standard from a model, manage standards.";

    /// <summary>Where standards are kept; tests point it elsewhere.</summary>
    public static StandardStore Store { get; set; } = StandardStore.Default();

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var action = (input["action"]?.ToString() ?? "run").ToLowerInvariant();
        try
        {
            switch (action)
            {
                case "standards":
                    return ToolHelpers.OkLean(new { standards = Store.List(), folder = Store.Folder });
                case "get":
                {
                    var standard = Store.Load(input["standard"]?.ToString());
                    return standard == null ? NotFound(input) : ToolHelpers.OkLean(JObject.Parse(standard.ToJson()));
                }
                case "save":
                {
                    if (input["definition"] is not JObject json)
                        return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "save needs definition: {name, rules:[...]}");
                    var standard = json.ToObject<OfficeStandard>()!;
                    var problems = StandardEngine.Validate(standard);
                    if (problems.Count > 0) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "Not saved: " + string.Join(" ", problems));
                    return ToolHelpers.OkLean(new { saved = standard.Name, rules = standard.Rules.Count, path = Store.Save(standard) });
                }
                case "delete":
                {
                    var name = input["standard"]?.ToString();
                    if (string.IsNullOrWhiteSpace(name)) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "delete needs standard");
                    return ToolHelpers.OkLean(new { deleted = Store.Delete(name!), standard = name });
                }
            }

            var (doc, error) = ToolHelpers.RequireDocument(session);
            if (doc == null) return error!;
            return action switch
            {
                "run" => Run(doc, input, session),
                "fix" => Fix(doc, input, session),
                "learn" => Learn(doc, input),
                _ => CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'. Use run, fix, learn, standards, get, save or delete.")
            };
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or System.IO.IOException or UnauthorizedAccessException)
        {
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, ex.Message);
        }
    }

    private static CortexResult<object> NotFound(JObject input) =>
        CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"No standard '{input["standard"]}'. Saved: {string.Join(", ", Store.List())}");

    private static List<string>? Only(JObject input) =>
        input["rules"] is JArray a ? a.Select(t => t.ToString()).ToList() : input["rules"]?.Type == JTokenType.String ? new List<string> { input["rules"]!.ToString() } : null;

    // ---------- Run ----------

    private static CortexResult<object> Run(Document doc, JObject input, CortexSession session)
    {
        var standard = Store.Load(input["standard"]?.ToString());
        if (standard == null) return NotFound(input);
        var problems = StandardEngine.Validate(standard);
        if (problems.Count > 0) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "The standard has problems: " + string.Join(" ", problems));
        var only = Only(input);
        var clock = Stopwatch.StartNew();
        var snapshot = Collect(doc, StandardEngine.Needs(standard, only), out var notes);
        var readMs = clock.ElapsedMilliseconds;
        var report = StandardEngine.Audit(standard, snapshot, only, input["maxIds"]?.Value<int>() ?? 30);
        notes.AddRange(report.Skipped);

        // A full run is remembered per model, so the next audit says whether it got better.
        int? previous = null;
        if (only == null || only.Count == 0)
        {
            try
            {
                var key = ProjectNotesTool.KeyOf(doc, session);
                previous = ProjectNotesTool.Memory.Load(key).Audits.LastOrDefault(a => a.Standard == report.Standard)?.Score;
                ProjectNotesTool.Memory.RecordAudit(key, doc.Title, new RevitFlux.Core.Memory.AuditRecord
                    { At = DateTime.Now, Standard = report.Standard, Score = report.Score, Findings = report.Findings.Count });
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { notes.Add("Score history not saved: " + ex.Message); }
        }

        return ToolHelpers.OkLean(new
        {
            standard = report.Standard,
            score = report.Score,
            grade = report.Grade,
            change = previous == null ? null : (report.Score - previous.Value) switch { 0 => "same as last audit", var d when d > 0 => $"+{d} since last audit", var d => $"{d} since last audit" },
            rulesChecked = report.RulesChecked,
            passed = report.Passed.Count,
            findings = report.Findings.Select(f => new
            {
                rule = f.Rule,
                title = f.Title,
                severity = f.Severity,
                count = f.Count,
                message = f.Message,
                fixable = f.Fixable,
                examples = f.Examples.Count > 0 ? f.Examples : null,
                ids = f.Ids,
                idsOmitted = f.IdsOmitted > 0 ? f.IdsOmitted : (int?)null
            }).ToList(),
            notes = notes.Count > 0 ? notes : null,
            ms = new { read = readMs, total = clock.ElapsedMilliseconds },
            next = report.Findings.Any(f => f.Fixable) ? "audit_model fix (dryRun first) fixes the fixable ones" : null
        });
    }

    // ---------- Fix ----------

    private static CortexResult<object> Fix(Document doc, JObject input, CortexSession session)
    {
        var standard = Store.Load(input["standard"]?.ToString());
        if (standard == null) return NotFound(input);
        var invalid = StandardEngine.Validate(standard);
        if (invalid.Count > 0) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "The standard has problems: " + string.Join(" ", invalid));
        var only = Only(input);
        var snapshot = Collect(doc, StandardEngine.Needs(standard, only), out var notes);
        var actions = StandardEngine.PlanFixes(standard, snapshot, only, notes);
        var rules = standard.Rules.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);

        // Elements someone else owns in a workshared model cannot be changed: left out, said so.
        if (doc.IsWorkshared)
        {
            var owned = actions.Where(a => rules[a.Rule].Target != "worksets" &&
                WorksharingUtils.GetCheckoutStatus(doc, ToolHelpers.ToElementId(a.Id)) == CheckoutStatus.OwnedByOtherUser).ToList();
            if (owned.Count > 0)
            {
                actions = actions.Except(owned).ToList();
                notes.Add($"{owned.Count} element{(owned.Count == 1 ? " is" : "s are")} owned by another user and left as they are");
            }
        }

        // A value that lives on the type changes every instance of that type, also ones outside
        // what was audited: resolved here, before approval, and only applied when asked for.
        var typeWide = TypeWideSets(doc, actions, rules);
        var allowTypeEdits = input["allowTypeEdits"]?.Value<bool?>() ?? false;
        if (typeWide.Count > 0 && !allowTypeEdits)
        {
            var skip = new HashSet<FixAction>(typeWide.SelectMany(t => t.actions));
            actions = actions.Where(a => !skip.Contains(a)).ToList();
            notes.Add($"{skip.Count} change{(skip.Count == 1 ? "" : "s")} would set a type parameter, which changes " +
                      $"{typeWide.Sum(t => t.instances)} instance(s) of {typeWide.Count} type(s): left out. Pass allowTypeEdits true to include them.");
        }
        else if (typeWide.Count > 0)
        {
            // One change per type, not one per instance that pointed at it.
            var seenTypes = new HashSet<long>();
            var keep = new HashSet<FixAction>();
            foreach (var t in typeWide) if (seenTypes.Add(t.typeId)) keep.Add(t.actions[0]);
            var drop = new HashSet<FixAction>(typeWide.SelectMany(t => t.actions).Where(a => !keep.Contains(a)));
            actions = actions.Where(a => !drop.Contains(a)).ToList();
        }
        var typeWideReport = typeWide.Count == 0 ? null : typeWide.Select(t => new
        {
            typeId = t.typeId, type = t.typeName, parameter = t.parameter,
            instances = t.instances, outsideAudit = t.outside
        }).ToList();

        object Preview(IEnumerable<FixAction> list) => list.Take(100).Select(a => new
        {
            rule = a.Rule, id = a.Id, kind = a.Kind, parameter = a.Parameter,
            before = a.Kind == "rename" ? a.Before : null, after = a.After
        }).ToList();

        if (ToolHelpers.GetDryRun(input))
            return ToolHelpers.OkLean(new
            {
                dryRun = true,
                changes = actions.Count,
                byRule = actions.GroupBy(a => a.Rule).ToDictionary(g => g.Key, g => g.Count()),
                preview = Preview(actions),
                previewOmitted = actions.Count > 100 ? actions.Count - 100 : (int?)null,
                typeWide = typeWideReport,
                notes = notes.Count > 0 ? notes : null,
                next = actions.Count > 0 ? "Run again with dryRun false to apply (one undo step)" : null
            });

        if (actions.Count == 0)
            return ToolHelpers.OkLean(new { changed = 0, notes = notes.Count > 0 ? notes : null });
        if (!session.RequestConfirmation("fix the model to the standard", actions.Count,
                $"{actions.Count} changes from '{standard.Name}': " + string.Join(", ", actions.GroupBy(a => a.Rule).Select(g => $"{g.Key} {g.Count()}"))))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Cancelled: nothing changed.");

        var failed = new List<object>();
        var done = 0;
        using (var tx = new Transaction(doc, "RevitFlux: Fix to standard"))
        {
            var txFailures = TransactionFailureHandling.SuppressWarnings(tx);
            if (tx.Start() != TransactionStatus.Started)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, "Revit did not start the change; nothing changed.");
            var templates = new Lazy<Dictionary<string, ElementId>>(() => new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                .Where(v => v.IsTemplate).GroupBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase));
            foreach (var a in actions)
            {
                try
                {
                    var why = Apply(doc, a, rules[a.Rule].Target, templates);
                    if (why == null) done++;
                    else failed.Add(new { rule = a.Rule, id = a.Id, error = why });
                }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or ArgumentException or InvalidOperationException)
                {
                    failed.Add(new { rule = a.Rule, id = a.Id, error = ex.Message });
                }
            }
            if (done == 0)
            {
                tx.RollBack();
                return CortexResult<object>.Fail(CortexErrorCode.Unknown, "Nothing could be changed; rolled back. First problems: " +
                    string.Join("; ", failed.Take(3).Select(f => JObject.FromObject(f)["error"])));
            }
            // Counted changes are only true once Revit has kept them.
            var status = tx.Commit();
            if (status != TransactionStatus.Committed)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                    $"Revit did not keep the changes ({status}): nothing changed. {TransactionFailureHandling.Describe(txFailures)}",
                    suggestion: "Fix the reported model errors and retry.");
        }
        return ToolHelpers.OkLean(new
        {
            changed = done,
            typeWide = typeWideReport,
            failed = failed.Count > 0 ? failed.Take(30).ToList() : null,
            failedOmitted = failed.Count > 30 ? failed.Count - 30 : (int?)null,
            notes = notes.Count > 0 ? notes : null,
            next = "audit_model run shows what is left"
        });
    }

    /// <summary>Applies one change; returns why it could not be made, or null.</summary>
    private static string? Apply(Document doc, FixAction a, string? target, Lazy<Dictionary<string, ElementId>> templates)
    {
        if (target == "worksets")
        {
            WorksetTable.RenameWorkset(doc, new WorksetId((int)a.Id), a.After);
            return null;
        }
        var element = doc.GetElement(ToolHelpers.ToElementId(a.Id));
        if (element == null) return "element not found";
        switch (a.Kind)
        {
            case "rename":
                if (element is Room room)
                {
                    var p = room.get_Parameter(BuiltInParameter.ROOM_NAME);
                    if (p == null || p.IsReadOnly) return "the room name cannot be set";
                    p.Set(a.After);
                }
                else element.Name = a.After;
                return null;
            case "set":
            {
                var p = FindParameter(doc, element, a.Parameter!);
                if (p == null) return $"no parameter '{a.Parameter}'";
                if (p.IsReadOnly) return $"'{a.Parameter}' is read-only";
                var ok = p.StorageType == StorageType.String ? p.Set(a.After) : p.SetValueString(a.After);
                return ok ? null : $"'{a.After}' is not a valid value for '{a.Parameter}'";
            }
            case "template":
            {
                if (element is not View view) return "not a view";
                if (!templates.Value.TryGetValue(a.After, out var id)) return $"no view template named '{a.After}'";
                if (!view.IsValidViewTemplate(id)) return $"'{a.After}' does not fit this view type";
                view.ViewTemplateId = id;
                return null;
            }
        }
        return $"unknown change '{a.Kind}'";
    }

    // ---------- Learn ----------

    /// <summary>
    /// Reads the naming of a model the office trusts and writes it as a standard: one rule per
    /// target (and per view type) whose names share a shape, with how many already follow it.
    /// </summary>
    private static CortexResult<object> Learn(Document doc, JObject input)
    {
        var name = input["standard"]?.ToString();
        if (string.IsNullOrWhiteSpace(name)) name = (string.IsNullOrWhiteSpace(doc.Title) ? "Office" : doc.Title) + " standard";
        var minShare = input["minShare"]?.Value<double>() ?? 0.6;
        var standard = new OfficeStandard { Name = name!, Description = $"Learned from '{doc.Title}' on {DateTime.Now:yyyy-MM-dd}." };
        var learned = new List<object>();
        var needs = new SnapshotNeeds();
        foreach (var t in new[] { "sheets", "levels", "grids", "views", "rooms" }) needs.Targets[t] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        needs.Targets["sheets"].Add("Sheet Number");
        var snapshot = Collect(doc, needs, out _);

        void Try(string id, string title, string target, IReadOnlyCollection<string> names, string? viewType = null, string? parameter = null)
        {
            var result = StandardEngine.LearnPattern(names, minShare);
            if (result == null) return;
            var (pattern, share, outliers) = result.Value;
            standard.Rules.Add(parameter == null
                ? new StandardRule { Id = id, Title = title, Check = RuleCheck.Naming, Target = target, ViewType = viewType, Pattern = pattern, Severity = "warning" }
                : new StandardRule { Id = id, Title = title, Check = RuleCheck.Value, Target = target, Parameter = parameter, Pattern = pattern, Severity = "warning" });
            learned.Add(new { rule = id, pattern, follows = $"{Math.Round(share * 100)}% of {names.Count}", outliers = outliers.Take(5).ToList(), outliersOmitted = outliers.Count > 5 ? outliers.Count - 5 : (int?)null });
        }

        List<string> Names(string target) => snapshot.Items.TryGetValue(target, out var l) ? l.Select(i => i.Name).ToList() : new List<string>();
        Try("sheet-numbers", "Sheet numbers", "sheets", snapshot.Items["sheets"].Select(i => i.Params.TryGetValue("Sheet Number", out var v) ? v ?? "" : "").ToList(), parameter: "Sheet Number");
        Try("level-names", "Level names", "levels", Names("levels"));
        Try("grid-names", "Grid names", "grids", Names("grids"));
        foreach (var group in snapshot.Items["views"].GroupBy(v => v.ViewType ?? "").Where(g => g.Count() >= 3 && g.Key is not ("Schedule" or "Legend" or "")))
            Try("view-names-" + group.Key.ToLowerInvariant(), $"{group.Key} view names", "views", group.Select(v => v.Name).ToList(), group.Key);
        // The usual hygiene comes along.
        standard.Rules.AddRange(OfficeStandard.Default().Rules.Where(r => r.Check == RuleCheck.Max || r.Id == "view-copies"));

        string? path = null;
        if (input["save"]?.Value<bool>() == true) path = Store.Save(standard);
        return ToolHelpers.OkLean(new
        {
            standard = standard.Name,
            learned,
            rules = standard.Rules.Count,
            saved = path,
            definition = path == null ? JObject.Parse(standard.ToJson()) : null,
            next = path == null ? "Check the patterns, then learn again with save true, or edit and save the definition" : $"audit_model run standard '{standard.Name}' (on any model)"
        });
    }

    // ---------- Reading the model ----------

    /// <summary>Reads the targets and measures the rules need, nothing else.</summary>
    public static ModelSnapshot Collect(Document doc, SnapshotNeeds needs, out List<string> notes)
    {
        notes = new List<string>();
        var snapshot = new ModelSnapshot();
        foreach (var pair in needs.Targets)
        {
            var parameters = pair.Value;
            List<ModelItem> Items<T>(IEnumerable<T> elements, Func<T, string> name) where T : Element =>
                elements.Select(e => Item(doc, e, name(e), parameters)).ToList();
            switch (pair.Key.ToLowerInvariant())
            {
                case "views":
                {
                    var views = UserViews(doc).ToList();
                    var items = Items(views, v => v.Name);
                    for (var i = 0; i < views.Count; i++)
                    {
                        items[i].ViewType = views[i].ViewType.ToString();
                        if (needs.ViewTemplates && views[i].ViewTemplateId != ElementId.InvalidElementId)
                            items[i].Template = doc.GetElement(views[i].ViewTemplateId)?.Name;
                    }
                    snapshot.Items["views"] = items;
                    break;
                }
                case "sheets": snapshot.Items["sheets"] = Items(new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Where(s => !s.IsPlaceholder), s => s.Name); break;
                case "levels": snapshot.Items["levels"] = Items(new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>(), l => l.Name); break;
                case "grids": snapshot.Items["grids"] = Items(new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>(), g => g.Name); break;
                case "rooms":
                    snapshot.Items["rooms"] = Items(new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>(),
                        r => r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? "");
                    break;
                case "families": snapshot.Items["families"] = Items(new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>(), f => f.Name); break;
                case "types": snapshot.Items["types"] = Items(new FilteredElementCollector(doc).WhereElementIsElementType().Cast<ElementType>().Where(t => t.Category != null), t => t.Name); break;
                case "materials": snapshot.Items["materials"] = Items(new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>(), m => m.Name); break;
                case "filters": snapshot.Items["filters"] = Items(new FilteredElementCollector(doc).OfClass(typeof(ParameterFilterElement)).Cast<ParameterFilterElement>(), f => f.Name); break;
                case "worksets":
                    snapshot.Items["worksets"] = !doc.IsWorkshared ? new List<ModelItem>() : new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset)
                        .Select(w => new ModelItem { Id = w.Id.IntegerValue, Name = w.Name }).ToList();
                    break;
                default:
                {
                    var category = CategoryResolver.ResolveToId(doc, pair.Key);
                    if (category == null)
                    {
                        notes.Add($"'{pair.Key}' is not a target or a category of this model; its rules found nothing");
                        snapshot.Items[pair.Key] = new List<ModelItem>();
                        break;
                    }
                    snapshot.Items[pair.Key] = Items(new FilteredElementCollector(doc).OfCategoryId(category).WhereElementIsNotElementType().ToElements(), e => e.Name);
                    break;
                }
            }
        }
        foreach (var measure in needs.Measures) Measure(doc, measure, snapshot);
        return snapshot;
    }

    private static IEnumerable<View> UserViews(Document doc) =>
        new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate && v.ViewType is not
            (ViewType.ProjectBrowser or ViewType.SystemBrowser or ViewType.Internal or ViewType.DrawingSheet or ViewType.Undefined));

    private static ModelItem Item(Document doc, Element e, string name, HashSet<string> parameters)
    {
        var item = new ModelItem { Id = ToolHelpers.GetElementIdValue(e.Id), Name = name };
        foreach (var p in parameters)
        {
            if (e is ViewSheet sheet && string.Equals(p, "Sheet Number", StringComparison.OrdinalIgnoreCase))
            {
                item.Params[p] = sheet.SheetNumber;
                continue;
            }
            var parameter = FindParameter(doc, e, p);
            if (parameter != null) item.Params[p] = parameter.StorageType == StorageType.String ? parameter.AsString() : parameter.AsValueString();
        }
        return item;
    }

    /// <summary>The element's parameter by name, else its type's.</summary>
    /// <summary>Set actions whose parameter lives on the type, grouped by type, with every
    /// instance of that type in the model and how many of them the audit did not list.</summary>
    private static List<(long typeId, string typeName, string parameter, int instances, int outside, List<FixAction> actions)> TypeWideSets(
        Document doc, List<FixAction> actions, Dictionary<string, StandardRule> rules)
    {
        var found = new List<(long typeId, string typeName, string parameter, List<FixAction> actions)>();
        foreach (var a in actions)
        {
            if (a.Kind != "set" || a.Parameter == null || rules[a.Rule].Target == "worksets") continue;
            var e = doc.GetElement(ToolHelpers.ToElementId(a.Id));
            if (e == null || e is ElementType || e.LookupParameter(a.Parameter) != null) continue;
            var typeId = e.GetTypeId();
            if (typeId == ElementId.InvalidElementId || doc.GetElement(typeId) is not ElementType type || type.LookupParameter(a.Parameter) == null) continue;
            var key = ToolHelpers.GetElementIdValue(typeId);
            var i = found.FindIndex(f => f.typeId == key && f.parameter == a.Parameter);
            if (i < 0) found.Add((key, type.Name, a.Parameter, new List<FixAction> { a }));
            else found[i].actions.Add(a);
        }
        if (found.Count == 0) return new List<(long, string, string, int, int, List<FixAction>)>();
        var wanted = new HashSet<long>(found.Select(f => f.typeId));
        var instances = new Dictionary<long, List<long>>();
        foreach (var e in new FilteredElementCollector(doc).WhereElementIsNotElementType())
        {
            var t = ToolHelpers.GetElementIdValue(e.GetTypeId());
            if (!wanted.Contains(t)) continue;
            if (!instances.TryGetValue(t, out var list)) instances[t] = list = new List<long>();
            list.Add(ToolHelpers.GetElementIdValue(e.Id));
        }
        return found.Select(f =>
        {
            var all = instances.TryGetValue(f.typeId, out var l) ? l : new List<long>();
            var listed = new HashSet<long>(f.actions.Select(a => a.Id));
            return (f.typeId, f.typeName, f.parameter, all.Count, all.Count(id => !listed.Contains(id)), f.actions);
        }).ToList();
    }

    private static Parameter? FindParameter(Document doc, Element e, string name)
    {
        var p = e.LookupParameter(name);
        if (p != null) return p;
        var typeId = e.GetTypeId();
        return typeId == ElementId.InvalidElementId ? null : doc.GetElement(typeId)?.LookupParameter(name);
    }

    private static void Measure(Document doc, string measure, ModelSnapshot snapshot)
    {
        void Set(IReadOnlyCollection<ElementId> ids, int? count = null)
        {
            snapshot.Measures[measure] = count ?? ids.Count;
            snapshot.MeasureIds[measure] = ids.Select(ToolHelpers.GetElementIdValue).ToList();
        }
        switch (measure)
        {
            case "warnings":
            {
                var warnings = doc.GetWarnings();
                Set(warnings.SelectMany(w => w.GetFailingElements()).Distinct().ToList(), warnings.Count);
                break;
            }
            case "in_place_families":
                Set(new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().Where(f => f.IsInPlace).Select(f => f.Id).ToList());
                break;
            case "cad_imports":
                Set(new FilteredElementCollector(doc).OfClass(typeof(ImportInstance)).Cast<ImportInstance>().Where(i => !i.IsLinked).Select(i => i.Id).ToList());
                break;
            case "unplaced_rooms":
                Set(new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>().Where(r => r.Area <= 0).Select(r => r.Id).ToList());
                break;
            case "unplaced_views":
            {
                var placed = new HashSet<ElementId>(new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>().Select(v => v.ViewId));
                Set(UserViews(doc).Where(v => v is not ViewSchedule && !placed.Contains(v.Id)).Select(v => v.Id).ToList());
                break;
            }
            case "sheets_without_views":
            {
                var withSchedules = new HashSet<ElementId>(new FilteredElementCollector(doc).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>()
                    .Where(s => !s.IsTitleblockRevisionSchedule).Select(s => s.OwnerViewId));
                Set(new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
                    .Where(s => !s.IsPlaceholder && s.GetAllViewports().Count == 0 && !withSchedules.Contains(s.Id)).Select(s => s.Id).ToList());
                break;
            }
            case "unused_families":
            {
                var used = new HashSet<ElementId>(new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
                    .Select(fi => fi.Symbol?.Family?.Id).Where(id => id != null)!);
                Set(new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().Where(f => f.IsEditable && !f.IsInPlace && !used.Contains(f.Id)).Select(f => f.Id).ToList());
                break;
            }
            case "groups":
                Set(new FilteredElementCollector(doc).OfClass(typeof(Group)).Select(g => g.Id).ToList());
                break;
            case "imported_line_patterns":
                Set(new FilteredElementCollector(doc).OfClass(typeof(LinePatternElement)).Where(l => l.Name.StartsWith("IMPORT-", StringComparison.OrdinalIgnoreCase)).Select(l => l.Id).ToList());
                break;
        }
    }
}
