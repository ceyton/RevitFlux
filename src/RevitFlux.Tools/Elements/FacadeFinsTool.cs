using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Facades;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Results;
using RevitFlux.Core.Security;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tasks;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Elements;

/// <summary>
/// "Study three vertical fin layouts on this façade." Reads a straight wall as a façade frame
/// (exterior side, orientation, grids of the host and linked models, openings), generates and
/// compares options in that frame, and builds only the chosen one, fin by fin against what was
/// built before: an unchanged rerun writes nothing, locked bays and hand edits are kept.
/// </summary>
[ToolSafety(false, false)]
public class FacadeFinsTool : ICortexTool
{
    public string Name => "facade_fins";
    public string Category => "Elements";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Vertical fin options on a façade: resolve it, study and compare layouts (count, widths, deviation, clearance, material), lock bays, override fins, apply the chosen one with minimal changes.";

    private const double Mm = 304.8;
    private static readonly FacadeStore Store = new FacadeStore();

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, error) = ToolHelpers.RequireDocument(session);
        if (doc == null) return error!;
        var action = (input["action"]?.ToString() ?? "study").Trim().ToLowerInvariant();
        try
        {
            var wall = FindWall(doc, input, session, out var problem);
            if (wall == null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, problem!);
            var facade = ReadFacade(doc, wall, out problem);
            if (facade == null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, problem!);
            var model = ModelIdentity.Resolve(doc, session).Key;
            switch (action)
            {
                case "resolve": return Resolve(doc, facade, model);
                case "study": return StudyOptions(doc, input, facade, model);
                case "lock":
                case "unlock":
                    var bays = (input["bays"] as JArray)?.Select(b => b.ToString()).ToList() ?? new List<string>();
                    if (bays.Count == 0) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "bays is required, e.g. [\"B|C\"] (see study: bays).");
                    var locked = Store.Update(model, facade.UniqueId, s =>
                    {
                        foreach (var b in bays)
                            if (action == "lock") { if (!s.Overrides.LockedBays.Contains(b)) s.Overrides.LockedBays.Add(b); }
                            else s.Overrides.LockedBays.Remove(b);
                    }).Overrides.LockedBays;
                    return CortexResult<object>.Ok(new JObject { ["locked"] = new JArray(locked) });
                case "override":
                    if (input["fins"] is not JObject fins) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "fins is required: {key: {depth, angle, width, omit}} or {key: null} to clear.");
                    var all = Store.Update(model, facade.UniqueId, s =>
                    {
                        foreach (var p in fins.Properties())
                            if (p.Value.Type == JTokenType.Null) s.Overrides.Fins.Remove(p.Name);
                            else s.Overrides.Fins[p.Name] = p.Value.ToObject<FinOverride>()!;
                    }).Overrides.Fins;
                    return CortexResult<object>.Ok(new JObject { ["overrides"] = JObject.FromObject(all) });
                case "apply": return Apply(doc, input, session, wall, facade, model);
                default:
                    return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"Unknown action '{action}'. Use resolve | study | lock | unlock | override | apply.");
            }
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"facade_fins {action} failed: {ex.Message}");
        }
    }

    // ---------- resolve / study ----------

    private static CortexResult<object> Resolve(Document doc, FacadeInfo f, string model)
    {
        var study = Store.Load(model, f.UniqueId);
        var types = FinTypes(doc);
        var o = new JObject
        {
            ["facade"] = f.Name, ["id"] = f.Id, ["length"] = Math.Round(f.Length), ["height"] = Math.Round(f.Height),
            ["faces"] = f.Orientation,
            ["grids"] = new JArray(f.Grids.Select(g => $"{g.Name} at {Math.Round(g.U)}{(g.Link != null ? " (" + g.Link + ")" : "")}")),
            ["openings"] = new JArray(f.Openings.Select(op => $"{op.Kind} {op.Name} {Math.Round(op.U0)}-{Math.Round(op.U1)}")),
            ["finTypes"] = new JArray(types.Take(30).Select(t => t.FamilyName + ": " + t.Name))
        };
        if (types.Count > 30) o["finTypesOmitted"] = types.Count - 30;
        if (types.Count == 0) o["finTypesNote"] = "no Generic Model family placed on a level is loaded: load a fin family before apply";
        if (f.Bearing == null) o["facesNote"] = "true north is not known: orientation unknown";
        if (study.Fins.Count > 0) o["built"] = $"{study.Fins.Count} fins, option {study.Option}, version {study.Version}";
        if (study.Overrides.LockedBays.Count > 0) o["locked"] = new JArray(study.Overrides.LockedBays);
        return CortexResult<object>.Ok(o);
    }

    private static List<FinSettings> Variants(JObject input, FacadeStudy study, out string? problem)
    {
        problem = null;
        var basis = input["settings"] is JObject s ? s.ToObject<FinSettings>()! : study.Settings?.Copy() ?? new FinSettings();
        if (input["variants"] is JArray list && list.Count > 0)
        {
            var result = new List<FinSettings>();
            foreach (var v in list)
            {
                var merged = JObject.FromObject(basis);
                if (v is JObject vo) merged.Merge(vo, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
                else merged["strategy"] = v.ToString();
                var settings = merged.ToObject<FinSettings>()!;
                settings.Name ??= settings.Strategy;
                result.Add(settings);
            }
            if (result.Count > 6) { problem = "at most 6 variants at a time"; return new List<FinSettings>(); }
            return result;
        }
        return FinGenerator.DefaultVariants(basis);
    }

    private static CortexResult<object> StudyOptions(Document doc, JObject input, FacadeInfo facade, string model)
    {
        var study = Store.Load(model, facade.UniqueId);
        var variants = Variants(input, study, out var problem);
        if (problem != null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, problem);
        var previous = study.Fins.Values.Select(r => r.Fin).ToList();
        var options = FinGenerator.Study(facade, variants, study.Overrides, previous);
        var plans = options.ToDictionary(o => o.Name, o => FinReconciler.Plan(o, study, uid => Current(doc, uid), facade));
        var body = FinReport.Compare(options);
        var rows = (JArray)body["options"]!;
        for (var i = 0; i < options.Count; i++)
        {
            var plan = plans[options[i].Name];
            var row = (JObject)rows[i];
            row["changes"] = plan.Writes == 0 && study.Fins.Count > 0 ? "none: already built" : string.Join(", ", plan.Counts.Where(c => c.Key != FinAction.Keep).Select(c => $"{c.Value} {c.Key.ToString().ToLowerInvariant()}"));
            if (plan.AffectedBays.Count > 0 && study.Fins.Count > 0) row["affectedBays"] = new JArray(plan.AffectedBays);
        }
        Store.Update(model, facade.UniqueId, s => s.Studied = options.Select(o => { var c = o.Settings.Copy(); c.Name = o.Name; return c; }).ToList());
        try
        {
            var folder = Path.Combine(CortexSettings.HomeFolder, "results");
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, $"facade-{facade.Id}-{DateTime.Now:yyyyMMdd-HHmmss}.svg");
            File.WriteAllText(file, FinReport.Svg(facade, options, plans));
            body["sketch"] = file;
        }
        catch (Exception ex) { body["sketchNote"] = "sketch not written: " + ex.Message; }
        body["next"] = "Show the user the comparison and the sketch; apply with option (name) after they choose. Nothing is built before that.";
        return CortexResult<object>.Ok(body);
    }

    // ---------- apply ----------

    private static CortexResult<object> Apply(Document doc, JObject input, CortexSession session, Wall wall, FacadeInfo facade, string model)
    {
        var study = Store.Load(model, facade.UniqueId);
        var name = input["option"]?.ToString();
        var settings = study.Studied.FirstOrDefault(s => s.Name == name);
        if (settings == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, study.Studied.Count == 0
                ? "Study the façade first, then apply one of its options by name."
                : $"option must be one of the last study: {string.Join(", ", study.Studied.Select(s => s.Name))}.");
        var option = FinGenerator.Generate(facade, settings, study.Overrides, study.Fins.Values.Select(r => r.Fin));
        option.Name = settings.Name ?? settings.Strategy;
        if (option.Infeasible) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, option.Unresolved[0]);
        var replaceEdited = input["replaceEdited"]?.Value<bool?>() ?? false;
        var restore = input["restore"]?.Value<bool?>() ?? false;
        var plan = FinReconciler.Plan(option, study, uid => Current(doc, uid), facade, replaceEdited, restore);
        var typeName = input["type"]?.ToString() ?? study.FamilyType;
        var symbol = FinTypes(doc).FirstOrDefault(t => t.FamilyName + ": " + t.Name == typeName);
        var digest = FinGenerator.Hash(option.Digest + "|" + string.Join(",", plan.Steps.Select(s => s.Action + ":" + s.Key)) + "|" + typeName);
        var report = CallReport.Current;
        if (report != null) report.TaskKey = "fins:" + facade.UniqueId;

        var summary = new JObject
        {
            ["option"] = option.Name, ["fins"] = option.Metrics.Count,
            ["changes"] = JObject.FromObject(plan.Counts.ToDictionary(c => c.Key.ToString().ToLowerInvariant(), c => c.Value)),
            ["affectedBays"] = new JArray(plan.AffectedBays), ["applyDigest"] = digest
        };
        var edited = plan.Steps.Where(s => s.Action == FinAction.HandEdited).Select(s => s.Key).ToList();
        if (edited.Count > 0) summary["handEdited"] = new JArray(edited.Take(20));
        var missing = plan.Steps.Where(s => s.Action == FinAction.Missing).Select(s => s.Key).ToList();
        if (missing.Count > 0) summary["deletedByHand"] = new JArray(missing.Take(20));
        if (option.Unresolved.Count > 0) summary["unresolved"] = new JArray(option.Unresolved.Take(10));

        if (symbol == null && plan.Steps.Any(s => s.Action == FinAction.Create))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                $"type is required: a fin family type, 'Family: Type' (resolve lists them){(typeName != null ? $"; '{typeName}' is not loaded" : "")}.",
                context: new Dictionary<string, object> { ["plan"] = summary });
        if (input["dryRun"]?.Value<bool?>() ?? true)
        {
            summary["dryRun"] = true;
            summary["next"] = plan.Writes == 0 ? "Nothing to change." : "Show the user, then apply with dryRun false and applyDigest.";
            report?.NoteStep(TaskStage.Preview, StepState.Done, $"{option.Name}: {plan.Writes} change(s), nothing written yet");
            return CortexResult<object>.Ok(summary);
        }
        if (plan.Writes == 0)
        {
            report?.NoteStep(TaskStage.Execute, StepState.Skipped, "already as planned: nothing written");
            summary["written"] = 0;
            return CortexResult<object>.Ok(summary);
        }
        if (input["applyDigest"]?.ToString() != digest)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "applyDigest is missing or the plan changed (model, overrides or option): preview again.",
                context: new Dictionary<string, object> { ["plan"] = summary });

        var deletes = plan.Steps.Count(s => s.Action == FinAction.Delete);
        var scope = session.CurrentScope();
        var decision = scope == null ? null : session.Authority.Decide(new ChangeRequest
        {
            Operation = "facade_fins", Scope = scope, Elements = plan.Writes,
            PlanId = "fins:" + facade.UniqueId, PlanRevision = study.Version + 1, PlanDigest = digest
        }, session.CurrentScope());
        if (decision?.Verdict == AuthorityVerdict.Refused) return CortexResult<object>.Fail(CortexErrorCode.PermissionDenied, decision.Reason);
        if (decision?.Verdict == AuthorityVerdict.Allowed) report?.NoteApproval(decision.Reason);
        else if (!session.RequestConfirmation("build fin option " + option.Name, plan.Writes,
                $"{plan.Steps.Count(x => x.Action == FinAction.Create)} new, {plan.Steps.Count(x => x.Action == FinAction.Update)} moved, {deletes} removed (only fins this workflow made), on '{facade.Name}'. Bays: {string.Join(", ", plan.AffectedBays)}."))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Cancelled: nothing changed.");

        var level = doc.GetElement(wall.LevelId) as Level;
        if (level == null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "The wall has no level to place fins on.");
        var paramNames = input["parameters"] as JObject;
        var notSet = new SortedSet<string>();
        var records = new Dictionary<string, FinRecord>();
        var gone = new List<string>();
        using (var tx = new Transaction(doc, "RevitFlux: Façade fins " + option.Name))
        {
            var failures = TransactionFailureHandling.SuppressWarnings(tx);
            tx.Start();
            if (symbol != null && !symbol.IsActive) symbol.Activate();
            var placed = new Dictionary<string, FamilyInstance>();
            var made = new List<(FamilyInstance Inst, Fin Fin)>();
            foreach (var step in plan.Steps)
            {
                switch (step.Action)
                {
                    case FinAction.Create:
                        var inst = doc.Create.NewFamilyInstance(Point(facade, step.Planned!, settings), symbol!, level, StructuralType.NonStructural);
                        placed[step.Key] = inst;
                        made.Add((inst, step.Planned!));
                        break;
                    case FinAction.Update:
                        var existing = (FamilyInstance)doc.GetElement(step.Record!.ElementUid);
                        Shape(doc, existing, facade, step.Planned!, settings, level, paramNames, notSet);
                        placed[step.Key] = existing;
                        break;
                    case FinAction.Delete:
                        doc.Delete(doc.GetElement(step.Record!.ElementUid).Id);
                        gone.Add(step.Key);
                        break;
                }
            }
            // A new instance says it is at the origin until Revit regenerates: moving it before that
            // puts it at twice its distance.
            doc.Regenerate();
            foreach (var m in made) Shape(doc, m.Inst, facade, m.Fin, settings, level, paramNames, notSet);
            doc.Regenerate();
            var off = placed.Where(p => !IsAt(p.Value, Point(facade, plan.Steps.First(s => s.Key == p.Key).Planned!, settings))).Select(p => p.Key).ToList();
            if (off.Count > 0)
            {
                tx.RollBack();
                report?.NoteStep(TaskStage.Execute, StepState.Failed, $"{off.Count} fin(s) did not land where planned");
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                    $"{off.Count} fin(s) did not land where planned ({string.Join(", ", off.Take(5))}): rolled back, nothing changed.");
            }
            foreach (var p in placed) records[p.Key] = new FinRecord { Fin = plan.Steps.First(s => s.Key == p.Key).Planned!, ElementUid = p.Value.UniqueId, Fingerprint = Fingerprint.Of(p.Value) };
            if (tx.Commit() != TransactionStatus.Committed)
            {
                report?.NoteStep(TaskStage.Execute, StepState.Failed, "Revit rolled the fins back");
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, "Revit rolled the change back: " + TransactionFailureHandling.Describe(failures));
            }
        }
        // Fingerprints are read after commit: what a later run compares against.
        foreach (var r in records.Values) r.Fingerprint = Fingerprint.Of(doc, r.ElementUid) ?? r.Fingerprint;
        var saved = Store.Update(model, facade.UniqueId, s =>
        {
            foreach (var key in gone) s.Fins.Remove(key);
            foreach (var key in s.Fins.Keys.Where(k => Current(doc, s.Fins[k].ElementUid) == null && !records.ContainsKey(k)).ToList())
                if (plan.Steps.All(st => st.Key != key || st.Action != FinAction.Missing)) s.Fins.Remove(key);
            foreach (var r in records) s.Fins[r.Key] = r.Value;
            s.FacadeFingerprint = facade.Fingerprint; s.Option = option.Name; s.Settings = settings; s.FamilyType = typeName; s.Version++;
        });
        report?.NoteStep(TaskStage.Execute, StepState.Done, $"{records.Count} fin(s) placed or moved, {gone.Count} removed, in one undo step");
        summary["written"] = plan.Writes;
        summary["version"] = saved.Version;
        if (notSet.Count > 0) summary["notSet"] = new JArray(notSet);
        return CortexResult<object>.Ok(summary);
    }

    /// <summary>The fin's root on the façade, standoff out from the exterior face.</summary>
    private static XYZ Point(FacadeInfo f, Fin fin, FinSettings s)
    {
        var p = f.ToModel(fin.U, s.Standoff);
        return new XYZ(p.X / Mm, p.Y / Mm, (f.BaseZ + fin.V0) / Mm);
    }

    /// <summary>Whether the fin stands at its planned point in plan, to 1 mm.</summary>
    private static bool IsAt(FamilyInstance inst, XYZ target) =>
        inst.Location is LocationPoint lp && new XYZ(lp.Point.X - target.X, lp.Point.Y - target.Y, 0).GetLength() * Mm < 1;

    /// <summary>Puts a fin where the plan says: point, turn (the family's +Y is its depth), height and sizes.</summary>
    private static void Shape(Document doc, FamilyInstance inst, FacadeInfo f, Fin fin, FinSettings s, Level level, JObject? names, SortedSet<string> notSet)
    {
        var lp = (LocationPoint)inst.Location;
        var target = Point(f, fin, s);
        lp.Point = new XYZ(target.X, target.Y, lp.Point.Z);
        var a = fin.Angle * Math.PI / 180;
        var depthDir = f.Outward * Math.Cos(a) + f.Direction * Math.Sin(a);
        var wanted = Math.Atan2(depthDir.Y, depthDir.X) - Math.PI / 2;
        var turn = wanted - lp.Rotation;
        if (Math.Abs(turn) > 1e-6) lp.Rotate(Line.CreateBound(lp.Point, lp.Point + XYZ.BasisZ), turn);
        var offset = inst.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM) ?? inst.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM);
        if (offset != null && !offset.IsReadOnly) offset.Set((f.BaseZ + fin.V0) / Mm - level.Elevation);
        void Set(string key, string fallback, double mm)
        {
            var paramName = names?[key]?.ToString() ?? fallback;
            var p = inst.LookupParameter(paramName);
            if (p == null || p.IsReadOnly || p.StorageType != StorageType.Double) { notSet.Add($"{key} ('{paramName}': no writable instance parameter)"); return; }
            p.Set(mm / Mm);
        }
        Set("depth", "Depth", fin.Depth);
        Set("width", "Width", fin.Width);
        Set("height", "Height", fin.V1 - fin.V0);
    }

    // ---------- reading ----------

    private static string? Current(Document doc, string uid) => Fingerprint.Of(doc, uid);

    private static List<FamilySymbol> FinTypes(Document doc) =>
        new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).OfCategory(BuiltInCategory.OST_GenericModel).Cast<FamilySymbol>()
            .Where(s => s.Family?.FamilyPlacementType == FamilyPlacementType.OneLevelBased)
            .OrderBy(s => s.FamilyName).ThenBy(s => s.Name).ToList();

    private static Wall? FindWall(Document doc, JObject input, CortexSession session, out string? problem)
    {
        problem = null;
        var token = input["wall"] ?? input["wallId"];
        Element? e = null;
        if (token != null)
            e = long.TryParse(token.ToString(), out var id) ? doc.GetElement(ToolHelpers.ToElementId(id)) : doc.GetElement(token.ToString());
        else
        {
            var selected = new Autodesk.Revit.UI.UIDocument(doc).Selection.GetElementIds();
            if (selected.Count == 1) e = doc.GetElement(selected.First());
            else if (selected.Count > 1) { problem = "Select one façade wall, or pass wall."; return null; }
        }
        if (e is Wall w && w.Location is LocationCurve { Curve: Line }) return w;
        problem = e == null ? "wall is required: the façade wall's id or UniqueId." : $"{e.Name} is not a straight wall: only straight façades are supported.";
        return null;
    }

    private static FacadeInfo? ReadFacade(Document doc, Wall wall, out string? problem)
    {
        problem = null;
        var line = (Line)((LocationCurve)wall.Location).Curve;
        var n = wall.Orientation;
        var outward = new P2(n.X, n.Y);
        var lenOut = outward.Length;
        if (lenOut < 0.5) { problem = "the wall has no horizontal exterior direction"; return null; }
        outward = outward * (1 / lenOut);
        // u runs left to right as seen from outside.
        var dir = new P2(-outward.Y, outward.X);
        var a = new P2(line.GetEndPoint(0).X * Mm, line.GetEndPoint(0).Y * Mm);
        var b = new P2(line.GetEndPoint(1).X * Mm, line.GetEndPoint(1).Y * Mm);
        double U(P2 p) => p.X * dir.X + p.Y * dir.Y;
        var first = U(a) <= U(b) ? a : b;
        var exterior = ExteriorOffset(wall, line, n) ?? wall.Width / 2 * Mm;
        var bb = wall.get_BoundingBox(null);
        var facade = new FacadeInfo
        {
            Id = ToolHelpers.GetElementIdValue(wall.Id), UniqueId = wall.UniqueId, Name = wall.Name + " " + ToolHelpers.GetElementIdValue(wall.Id),
            Origin = first + outward * exterior, Direction = dir, Outward = outward, Length = line.Length * Mm,
            Height = (bb.Max.Z - bb.Min.Z) * Mm, BaseZ = bb.Min.Z * Mm
        };
        try
        {
            var position = doc.ActiveProjectLocation.GetProjectPosition(XYZ.Zero);
            var projectBearing = Math.Atan2(outward.X, outward.Y) * 180 / Math.PI;
            facade.Bearing = ((projectBearing + position.Angle * 180 / Math.PI) % 360 + 360) % 360;
        }
        catch (Exception) { }
        facade.Fingerprint = FinGenerator.Hash(Fingerprint.Of(wall) + "|" + Math.Round(facade.Length) + "|" + Math.Round(facade.Height) + "|" + Math.Round(exterior));

        // Grids of the host model and of loaded links, in host coordinates.
        void AddGrids(Document source, Transform t, string? link)
        {
            foreach (var g in new FilteredElementCollector(source).OfClass(typeof(Grid)).Cast<Grid>())
            {
                if (g.Curve is not Line gl) continue;
                var p0 = t.OfPoint(gl.GetEndPoint(0)); var p1 = t.OfPoint(gl.GetEndPoint(1));
                var gp = new P2(p0.X * Mm, p0.Y * Mm); var gd = new P2((p1.X - p0.X) * Mm, (p1.Y - p0.Y) * Mm);
                var glen = gd.Length;
                if (glen < 1) continue;
                gd = gd * (1 / glen);
                var cross = dir.X * gd.Y - dir.Y * gd.X;
                if (Math.Abs(cross) < 0.3) continue; // nearly parallel to the façade
                var diff = gp - facade.Origin;
                var u = (diff.X * gd.Y - diff.Y * gd.X) / cross;
                var s = (diff.X * dir.Y - diff.Y * dir.X) / cross;
                if (u < 0 || u > facade.Length || s < -1000 || s > glen + 1000) continue;
                if (facade.Grids.Any(x => x.Name == g.Name && Math.Abs(x.U - u) < 10)) continue;
                var name = facade.Grids.Any(x => x.Name == g.Name) ? g.Name + "'" : g.Name;
                facade.Grids.Add(new FacadeGrid { Name = name, Id = ToolHelpers.GetElementIdValue(g.Id), U = Math.Round(u, 1), Link = link });
            }
        }
        AddGrids(doc, Transform.Identity, null);
        foreach (var li in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
        {
            var ld = li.GetLinkDocument();
            if (ld != null) AddGrids(ld, li.GetTotalTransform(), ld.Title);
        }
        facade.Grids.Sort((x, y) => x.U.CompareTo(y.U));

        foreach (var id in wall.FindInserts(true, false, false, false))
        {
            if (doc.GetElement(id) is not FamilyInstance fi || fi.Category == null) continue;
            var box = fi.get_BoundingBox(null);
            if (box == null) continue;
            var cat = ToolHelpers.GetElementIdValue(fi.Category.Id);
            var kind = cat == (long)BuiltInCategory.OST_Doors ? "door" : cat == (long)BuiltInCategory.OST_Windows ? "window" : "other";
            var us = new[] { box.Min, box.Max, new XYZ(box.Min.X, box.Max.Y, 0), new XYZ(box.Max.X, box.Min.Y, 0) }
                .Select(p => (p.X * Mm - facade.Origin.X) * dir.X + (p.Y * Mm - facade.Origin.Y) * dir.Y).ToList();
            facade.Openings.Add(new FacadeOpening
            {
                Id = ToolHelpers.GetElementIdValue(fi.Id), Kind = kind, Name = fi.Symbol?.Name ?? "",
                U0 = Math.Round(us.Min()), U1 = Math.Round(us.Max()), V0 = Math.Round(box.Min.Z * Mm - facade.BaseZ), V1 = Math.Round(box.Max.Z * Mm - facade.BaseZ)
            });
        }
        facade.Openings.Sort((x, y) => x.U0.CompareTo(y.U0));
        return facade;
    }

    /// <summary>Distance from the location line to the exterior face (mm), from the face itself.</summary>
    private static double? ExteriorOffset(Wall wall, Line line, XYZ n)
    {
        try
        {
            foreach (var r in HostObjectUtils.GetSideFaces(wall, ShellLayerType.Exterior))
                if (wall.GetGeometryObjectFromReference(r) is PlanarFace face)
                    return (face.Origin - line.GetEndPoint(0)).DotProduct(n) * Mm;
        }
        catch (Exception) { }
        return null;
    }
}
