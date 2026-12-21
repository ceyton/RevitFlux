using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tasks;
using RevitFlux.Core.Tools;
using RevitFlux.Core.Workflows;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Sheets;

/// <summary>
/// "Make sheets for these rooms like this one." Learns the drawing logic of a reference sheet
/// (views, scales, templates, layout, names), compares every candidate room with the room it
/// draws, and makes a plan, interior elevations and a sheet per room the architect approved,
/// one undo unit per room, measured after regeneration. Never edits an existing sheet or view.
/// Tags and dimensions are not placed: the reply says so.
/// </summary>
[ToolSafety(false, false)]
public class DrawingPackageTool : ICortexTool
{
    public string Name => "drawing_package";
    public string Category => "Sheets";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Sheets for many rooms like one reference sheet: learn its drawing logic, compare rooms (same, mirrored, exceptions), plan, apply approved rooms one unit each, review changed doors.";

    internal const double Mm = 304.8;
    private static readonly PackageStore Store = new PackageStore();

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, error) = ToolHelpers.RequireDocument(session);
        if (doc == null) return error!;
        var action = (input["action"]?.ToString() ?? "plan").Trim().ToLowerInvariant();
        try
        {
            switch (action)
            {
                case "list": return CortexResult<object>.Ok(new JObject { ["rules"] = new JArray(Store.List()) });
                case "learn": return Learn(doc, input, session);
                case "rules": return WithRules(input, r => CortexResult<object>.Ok(Describe(r, full: true)));
                case "lock":
                case "unlock": return Lock(input, action == "lock");
                case "approve": return Approve(doc, input, session);
                case "protect":
                case "unprotect": return Protect(doc, input, session, action == "protect");
                case "delete":
                    var name = input["name"]?.ToString() ?? "";
                    return Store.DeleteRules(name) ? CortexResult<object>.Ok(new JObject { ["deleted"] = name })
                        : CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, $"No rules named '{name}'.");
                case "plan":
                case "review": return WithRules(input, r => Plan(doc, input, session, r, action == "review"));
                case "apply": return WithRules(input, r => Apply(doc, input, session, r));
                default:
                    return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                        $"Unknown action '{action}'. Use list | learn | rules | lock | unlock | approve | protect | unprotect | plan | review | apply | delete.");
            }
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"drawing_package {action} failed: {ex.Message}");
        }
    }

    // ---------- learn ----------

    private static CortexResult<object> Learn(Document doc, JObject input, CortexSession session)
    {
        var name = input["name"]?.ToString()?.Trim() ?? "";
        if (!PackageStore.ValidName(name))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "name is required: letters, digits, space, . - ( ) _ (up to 80).");
        var sheet = FindSheet(doc, input["sheet"] ?? input["sheetId"]);
        if (sheet == null) return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, "sheet (id or number) is required: the reference sheet.");

        var reference = ReadSheet(doc, sheet, out var problem);
        if (reference == null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, problem!);

        var notes = new List<string>();
        var roomToken = input["room"] ?? input["roomId"];
        var room = roomToken != null ? FindRoom(doc, roomToken) : GuessRoom(doc, sheet, notes);
        if (room == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "Could not tell which room the sheet draws: pass room (id or UniqueId).");
        var phase = PhaseOf(doc, room);
        var info = ReadRooms(doc, new[] { room }, phase).Single();
        FillCropMargins(doc, sheet, reference, info);

        var noGo = new List<Rect2>();
        if (input["noGo"] is JArray zones)
            foreach (var z in zones.OfType<JArray>().Where(z => z.Count == 4))
                noGo.Add(new Rect2(z[0].Value<double>(), z[1].Value<double>(), z[2].Value<double>(), z[3].Value<double>()));
        var margin = input["margin"]?.Value<double?>() ?? SheetRuleLearner.DefaultMargin;
        var rules = SheetRuleLearner.Learn(name, reference, info, noGo, margin);
        rules.Model = ModelKey(doc, session);
        if (rules.Roles.Count == 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"{sheet.SheetNumber} holds no plan or elevation of the room: nothing to repeat.",
                context: new Dictionary<string, object> { ["notRepeated"] = rules.NotRepeated });
        // A rule learned again keeps what the architect locked and approved.
        var old = Store.LoadRules(name);
        if (old != null)
        {
            foreach (var locked in old.Rules.Where(r => r.Locked))
            {
                var now = rules.Rules.FirstOrDefault(r => r.Key == locked.Key);
                if (now == null) continue;
                if (now.Value != locked.Value) notes.Add($"{locked.Key} is locked at '{locked.Value}': the new reference says '{now.Value}', kept the lock");
                now.Value = locked.Value; now.Locked = true;
            }
            if (old.Example.UniqueId == rules.Example.UniqueId) rules.Approved = old.Approved;
            else if (old.Approved.Count > 0) notes.Add("the example room changed: approve the variants again");
        }
        if (input["save"]?.Value<bool?>() ?? true) Store.SaveRules(rules);
        var body = Describe(rules, full: true);
        if (notes.Count > 0) body["notes"] = new JArray(notes);
        body["next"] = "Check the rules with the architect (lock the ones they confirm), then plan.";
        return CortexResult<object>.Ok(body);
    }

    private static JObject Describe(PackageRules r, bool full)
    {
        var o = new JObject
        {
            ["name"] = r.Name, ["reference"] = r.ReferenceSheet, ["example"] = r.Example.Number + " " + r.Example.Name,
            ["titleBlock"] = r.TitleBlockType,
            ["views"] = new JArray(r.Roles.Select(v => $"{v.Role}{(v.Side != null ? " (" + v.Side + ")" : "")} 1:{v.Scale} {v.Template ?? "no template"} row {v.Row + 1} col {v.Column + 1}")),
            ["approved"] = new JArray(r.Approved.Keys.OrderBy(k => k))
        };
        if (full)
        {
            o["rules"] = new JArray(r.Rules.Select(x => new JObject
            {
                ["key"] = x.Key, ["value"] = x.Value, ["evidence"] = x.Evidence, ["confidence"] = x.Confidence
            }.Also(j => { if (x.Locked) j["locked"] = true; })));
            if (r.NotRepeated.Count > 0) o["notRepeated"] = new JArray(r.NotRepeated);
        }
        return o;
    }

    private static CortexResult<object> WithRules(JObject input, Func<PackageRules, CortexResult<object>> then)
    {
        var name = input["name"]?.ToString() ?? "";
        var rules = Store.LoadRules(name);
        if (rules == null)
        {
            var known = Store.List();
            return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound,
                known.Count == 0 ? "No package rules yet: learn from a reference sheet first." : $"No rules named '{name}'. Known: {string.Join(", ", known)}.");
        }
        return then(rules);
    }

    private static CortexResult<object> Lock(JObject input, bool locked) => WithRules(input, rules =>
    {
        var keys = (input["keys"] as JArray)?.Select(k => k.ToString()).ToList() ?? new List<string>();
        var unknown = keys.Where(k => rules.Rules.All(r => r.Key != k)).ToList();
        if (keys.Count == 0 || unknown.Count > 0)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                (keys.Count == 0 ? "keys is required" : $"unknown: {string.Join(", ", unknown)}") + $". Rules: {string.Join(", ", rules.Rules.Select(r => r.Key))}.");
        foreach (var r in rules.Rules.Where(r => keys.Contains(r.Key))) r.Locked = locked;
        Store.SaveRules(rules);
        return CortexResult<object>.Ok(new JObject { [locked ? "locked" : "unlocked"] = new JArray(keys) });
    });

    // ---------- approve / protect ----------

    private static CortexResult<object> Approve(Document doc, JObject input, CortexSession session) => WithRules(input, rules =>
    {
        var variant = input["variant"]?.ToString()?.ToLowerInvariant();
        if (variant != "same" && variant != "mirrored")
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "variant must be same or mirrored.");
        var room = FindRoom(doc, input["room"] ?? input["roomId"]);
        if (room == null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "room is required: the room of this variant the architect checked.");
        var info = ReadRooms(doc, new[] { room }, PhaseOf(doc, room)).Single();
        var comparison = RoomMatch.Compare(rules.Example, RoomShape.Of(rules.Example), info, RoomShape.Of(info));
        var kind = comparison.Kind == MatchKind.Same ? "same" : comparison.Kind == MatchKind.Mirrored ? "mirrored" : "different";
        if (kind != variant)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"{info.Number} is {kind} compared with the example, not {variant}"
                + (comparison.Differences.Count > 0 ? ": " + string.Join("; ", comparison.Differences) : "."));
        // The architect approves in Revit: the assistant cannot approve a variant on its own.
        if (!session.RequestConfirmation($"approve the {variant} variant of '{rules.Name}'", 1,
                $"Rooms like {info.Number} {info.Name} ({comparison.Map!.Name}) get the reference's views and sheet layout.", critical: true))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Not approved: nothing changed.");
        rules.Approved[variant!] = info.UniqueId;
        Store.SaveRules(rules);
        return CortexResult<object>.Ok(new JObject { ["approved"] = variant, ["room"] = info.Number, ["map"] = comparison.Map.Name });
    });

    private static CortexResult<object> Protect(Document doc, JObject input, CortexSession session, bool on)
    {
        var rooms = (input["rooms"] as JArray)?.Select(t => FindRoom(doc, t)).ToList() ?? new List<Room?>();
        if (rooms.Count == 0 || rooms.Any(r => r == null))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "rooms is required (ids or UniqueIds of rooms).");
        var reason = input["reason"]?.ToString() ?? "protected by the architect";
        var ledger = Store.UpdateLedger(ModelKey(doc, session), l =>
        {
            foreach (var r in rooms)
                if (on) l.Protected[r!.UniqueId] = reason; else l.Protected.Remove(r!.UniqueId);
        });
        return CortexResult<object>.Ok(new JObject { [on ? "protected" : "unprotected"] = new JArray(rooms.Select(r => r!.Number)), ["total"] = ledger.Protected.Count });
    }

    // ---------- plan ----------

    private sealed class Snapshot
    {
        public PackagePlan Plan = null!;
        public PackageContext Context = null!;
        public Dictionary<string, double> LevelZ = new Dictionary<string, double>();
        public Dictionary<string, ElementId> Levels = new Dictionary<string, ElementId>();
        public string Digest = "";
    }

    private static Snapshot Build(Document doc, JObject input, CortexSession session, PackageRules rules, out string? problem)
    {
        problem = null;
        var model = ModelKey(doc, session);
        var context = Context(doc, model);
        var rooms = Candidates(doc, input, rules, out problem);
        var snapshot = new Snapshot { Context = context };
        var infos = new List<RoomInfo>();
        foreach (var group in rooms.GroupBy(r => ToolHelpers.GetElementIdValue(PhaseIdOf(r))))
            infos.AddRange(ReadRooms(doc, group.ToList(), PhaseOf(doc, group.First()), snapshot.LevelZ, snapshot.Levels));
        var choices = new Dictionary<string, string>();
        if (input["choices"] is JObject given)
            foreach (var p in given.Properties())
                if (FindRoom(doc, p.Name) is Room r) choices[r.UniqueId] = p.Value.ToString();
        snapshot.Plan = PackagePlanner.Plan(rules, infos, context, choices);
        snapshot.Digest = Hash(string.Join("|", snapshot.Plan.Items.Where(i => i.Status == PackageStatus.Package).Select(i => i.Digest)) + "|" + model);
        return snapshot;
    }

    private static CortexResult<object> Plan(Document doc, JObject input, CortexSession session, PackageRules rules, bool reviewOnly)
    {
        var snap = Build(doc, input, session, rules, out var problem);
        if (problem != null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, problem);
        if (reviewOnly) snap.Plan.Items.RemoveAll(i => !snap.Context.Records.ContainsKey(i.Room.UniqueId));
        if (input["rooms"] is JArray named)
        {
            var shown = new HashSet<string>(named.Select(t => FindRoom(doc, t)?.UniqueId ?? ""));
            snap.Plan.Items.RemoveAll(i => !shown.Contains(i.Room.UniqueId));
        }
        var report = CallReport.Current;
        if (report != null) report.TaskKey = "package:" + rules.Name;
        var summary = snap.Plan.Summary(input["detail"]?.Value<bool?>() ?? false, input["take"]?.Value<int?>() ?? 50);
        var ready = snap.Plan.Items.Count(i => i.Status == PackageStatus.Package);
        report?.NoteStep(TaskStage.Plan, StepState.Done, $"'{rules.Name}': {snap.Plan.Items.Count} room(s), {ready} ready");
        if (ready > 0)
        {
            summary["planDigest"] = snap.Digest;
            summary["next"] = "Show the user the typical rooms and the exceptions apart; then apply with planDigest (rooms: the ones they accept).";
        }
        else if (snap.Plan.Items.Any(i => i.Status == PackageStatus.AwaitingApproval))
            summary["next"] = "Ask the architect to check one room of each variant, then approve it (variant + room).";
        return CortexResult<object>.Ok(summary);
    }

    // ---------- apply ----------

    private static CortexResult<object> Apply(Document doc, JObject input, CortexSession session, PackageRules rules)
    {
        var snap = Build(doc, input, session, rules, out var problem);
        if (problem != null) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, problem);
        var report = CallReport.Current;
        if (report != null) report.TaskKey = "package:" + rules.Name;
        var ready = snap.Plan.Items.Where(i => i.Status == PackageStatus.Package).ToList();
        if (input["dryRun"]?.Value<bool?>() ?? true)
        {
            if (input["rooms"] is JArray asked)
            {
                var shown = new HashSet<string>(asked.Select(t => FindRoom(doc, t)?.UniqueId ?? ""));
                snap.Plan.Items.RemoveAll(i => !shown.Contains(i.Room.UniqueId));
                ready = snap.Plan.Items.Where(i => i.Status == PackageStatus.Package).ToList();
            }
            var preview = snap.Plan.Summary(detail: true);
            if (ready.Count > 0) preview["planDigest"] = snap.Digest;
            preview["dryRun"] = true;
            report?.NoteStep(TaskStage.Preview, StepState.Done, $"{ready.Count} package(s) ready; nothing changed yet");
            return CortexResult<object>.Ok(preview);
        }
        var given = input["planDigest"]?.ToString() ?? "";
        if (given != snap.Digest)
        {
            report?.NoteStep(TaskStage.Plan, StepState.Failed, "the model or the rules changed since the plan");
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                string.IsNullOrEmpty(given) ? "planDigest is required: plan first and show it to the user." : "The plan changed since it was shown (rooms, doors, sheets or rules): plan again and show the new one.",
                context: new Dictionary<string, object> { ["current"] = snap.Plan.Summary(), ["planDigest"] = snap.Digest });
        }
        var chosen = ready;
        if (input["rooms"] is JArray only)
        {
            var wanted = new HashSet<string>(only.Select(t => FindRoom(doc, t)?.UniqueId ?? "?"));
            var notReady = wanted.Where(u => ready.All(i => i.Room.UniqueId != u)).ToList();
            if (notReady.Count > 0)
                return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, $"{notReady.Count} of the rooms given are not ready to package in this plan (see plan).");
            chosen = ready.Where(i => wanted.Contains(i.Room.UniqueId)).ToList();
        }
        if (chosen.Count == 0) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No room is ready to package.");

        var scope = session.CurrentScope();
        var decision = scope == null ? null : session.Authority.Decide(new ChangeRequest
        {
            Operation = "drawing_package", Scope = scope, Elements = chosen.Count,
            PlanId = "package:" + rules.Name, PlanRevision = 1, PlanDigest = snap.Digest
        }, session.CurrentScope());
        if (decision?.Verdict == AuthorityVerdict.Refused)
        {
            report?.NoteStep(TaskStage.Authorize, StepState.Failed, decision.Reason);
            return CortexResult<object>.Fail(CortexErrorCode.PermissionDenied, decision.Reason);
        }
        if (decision?.Verdict == AuthorityVerdict.Allowed) report?.NoteApproval(decision.Reason);
        else if (!session.RequestConfirmation("make drawing packages", chosen.Count,
                $"{chosen.Count} sheet set(s) like {rules.ReferenceSheet}: {string.Join(", ", chosen.Take(8).Select(i => i.Room.Number))}{(chosen.Count > 8 ? ", ..." : "")}. One undo step per room; no existing sheet or view is changed."))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Cancelled: nothing changed.");

        var done = new JArray();
        var failed = new JArray();
        var maker = new PackageMaker(doc, rules, snap.LevelZ, snap.Levels);
        foreach (var item in chosen)
        {
            var notesBefore = item.Notes.Count;
            var made = maker.Make(item, out var failure);
            if (made == null) { failed.Add(new JObject { ["room"] = item.Room.Number, ["why"] = failure }); continue; }
            Store.UpdateLedger(snap.Context.Model, l => l.Records[item.Room.UniqueId] = made);
            var row = new JObject { ["room"] = item.Room.Number, ["sheet"] = made.SheetNumber, ["views"] = made.Views.Count };
            if (item.Notes.Count > notesBefore) row["notes"] = new JArray(item.Notes.Skip(notesBefore));
            done.Add(row);
        }
        report?.NoteStep(TaskStage.Execute, failed.Count == 0 ? StepState.Done : StepState.Failed,
            $"{done.Count} package(s) made, {failed.Count} rolled back");
        if (done.Count > 0)
            report?.NoteStep(TaskStage.Verify, StepState.Done, "every viewport measured after regeneration: inside the safe area, no overlaps");
        var body = new JObject { ["made"] = done, ["planDigest"] = snap.Digest };
        if (failed.Count > 0) body["failed"] = failed;
        body["notCovered"] = new JArray(snap.Plan.Unproven);
        var left = snap.Plan.Items.Count(i => i.Status != PackageStatus.Package) + (ready.Count - chosen.Count);
        if (left > 0) body["leftAlone"] = left;
        return failed.Count > 0 && done.Count == 0
            ? CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, "No package was made: " + string.Join("; ", failed.Select(f => f["room"] + ": " + f["why"])),
                context: new Dictionary<string, object> { ["failed"] = failed })
            : CortexResult<object>.Ok(body);
    }

    // ---------- reading ----------

    private static PackageContext Context(Document doc, string model)
    {
        var ledger = Store.Ledger(model);
        var context = new PackageContext { Model = model, Records = ledger.Records, Protected = new Dictionary<string, string>(ledger.Protected) };
        foreach (var s in new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>()) context.SheetNumbers.Add(s.SheetNumber);
        foreach (var v in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>())
            if (v.IsTemplate) context.Templates.Add(v.Name); else context.ViewNames.Add(v.Name);
        foreach (var tb in new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).OfCategory(BuiltInCategory.OST_TitleBlocks).Cast<FamilySymbol>())
            context.TitleBlocks.Add(tb.FamilyName + ": " + tb.Name);
        context.RecordAlive = r => doc.GetElement(r.SheetUid) is ViewSheet;
        // A package whose sheet went out in a revision is issued: left as it is.
        foreach (var record in ledger.Records.Values)
        {
            if (doc.GetElement(record.SheetUid) is not ViewSheet sheet || context.Protected.ContainsKey(record.RoomUid)) continue;
            var issued = sheet.GetAllRevisionIds().Select(id => doc.GetElement(id) as Revision).FirstOrDefault(r => r != null && r.Issued);
            if (issued != null) context.Protected[record.RoomUid] = $"its sheet {sheet.SheetNumber} is issued ({issued.Description}): changes go through a new revision";
        }
        return context;
    }

    /// <summary>The rooms a plan covers: those the scope picks (same name as the example by
    /// default) plus any named. plan and apply build the same set, so a digest shown by plan
    /// still matches when apply names only the accepted rooms.</summary>
    private static List<Room> Candidates(Document doc, JObject input, PackageRules rules, out string? problem)
    {
        problem = null;
        var all = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>().ToList();
        var by = (input["scope"]?.ToString() ?? "name").ToLowerInvariant();
        var picked = by switch
        {
            "all" => all,
            "level" => all.Where(r => r.Level?.Name == rules.Example.Level).ToList(),
            _ => all.Where(r => string.Equals(RoomName(r), rules.Example.Name, StringComparison.OrdinalIgnoreCase)).ToList()
        };
        if (input["rooms"] is JArray ids)
        {
            var named = ids.Select(t => FindRoom(doc, t)).ToList();
            if (named.Any(r => r == null)) problem = "Some of rooms are not rooms of this model.";
            foreach (var r in named.OfType<Room>())
                if (picked.All(p => p.UniqueId != r.UniqueId)) picked.Add(r);
        }
        return picked;
    }

    private static string RoomName(Room r) => r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? r.Name;

    private static ElementId PhaseIdOf(Room r) => r.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId() ?? ElementId.InvalidElementId;

    private static Phase? PhaseOf(Document doc, Room r) =>
        doc.GetElement(PhaseIdOf(r)) as Phase ?? doc.Phases.Cast<Phase>().LastOrDefault();

    private static List<RoomInfo> ReadRooms(Document doc, IList<Room> rooms, Phase? phase,
        Dictionary<string, double>? levelZ = null, Dictionary<string, ElementId>? levels = null)
    {
        var plansByLevel = new HashSet<long>(new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
            .Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel != null).Select(v => ToolHelpers.GetElementIdValue(v.GenLevel.Id)));
        var wanted = new HashSet<long>(rooms.Select(r => ToolHelpers.GetElementIdValue(r.Id)));
        var openings = new Dictionary<long, List<RoomOpening>>();
        var fixtures = new Dictionary<long, List<RoomFixture>>();
        var neighbours = new Dictionary<long, SortedSet<string>>();
        if (phase != null)
        {
            foreach (var fi in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Doors).WhereElementIsNotElementType().OfType<FamilyInstance>())
            {
                Room? from = null, to = null;
                try { from = fi.get_FromRoom(phase); to = fi.get_ToRoom(phase); } catch (Exception) { }
                foreach (var (side, other) in new[] { (from, to), (to, from) })
                {
                    if (side == null) continue;
                    var key = ToolHelpers.GetElementIdValue(side.Id);
                    if (!wanted.Contains(key)) continue;
                    if (!openings.TryGetValue(key, out var list)) openings[key] = list = new List<RoomOpening>();
                    var at = (fi.Location as LocationPoint)?.Point;
                    var width = fi.Symbol?.get_Parameter(BuiltInParameter.DOOR_WIDTH)?.AsDouble()
                                ?? fi.get_Parameter(BuiltInParameter.DOOR_WIDTH)?.AsDouble() ?? 0;
                    list.Add(new RoomOpening
                    {
                        Id = ToolHelpers.GetElementIdValue(fi.Id), UniqueId = fi.UniqueId,
                        At = at == null ? default : new P2(at.X * Mm, at.Y * Mm), Width = width * Mm,
                        Family = fi.Symbol?.FamilyName + ": " + fi.Symbol?.Name, Fingerprint = Fingerprint.Of(fi)
                    });
                    if (other != null)
                    {
                        if (!neighbours.TryGetValue(key, out var n)) neighbours[key] = n = new SortedSet<string>();
                        n.Add(RoomName(other));
                    }
                }
            }
            foreach (var fi in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_PlumbingFixtures).WhereElementIsNotElementType().OfType<FamilyInstance>())
            {
                Room? room = null;
                try { room = fi.get_Room(phase); } catch (Exception) { }
                if (room == null || !wanted.Contains(ToolHelpers.GetElementIdValue(room.Id))) continue;
                var at = (fi.Location as LocationPoint)?.Point;
                if (at == null) continue;
                var key = ToolHelpers.GetElementIdValue(room.Id);
                if (!fixtures.TryGetValue(key, out var list)) fixtures[key] = list = new List<RoomFixture>();
                list.Add(new RoomFixture { Id = ToolHelpers.GetElementIdValue(fi.Id), Category = fi.Category?.Name ?? "", Family = fi.Symbol?.FamilyName ?? "", At = new P2(at.X * Mm, at.Y * Mm) });
            }
        }

        var options = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
        var result = new List<RoomInfo>();
        foreach (var room in rooms)
        {
            var key = ToolHelpers.GetElementIdValue(room.Id);
            var info = new RoomInfo
            {
                Id = key, UniqueId = room.UniqueId, Number = room.Number, Name = RoomName(room), Level = room.Level?.Name ?? "",
                Phase = phase?.Name ?? "", Height = room.UnboundedHeight * Mm,
                HasParentPlan = room.Level != null && plansByLevel.Contains(ToolHelpers.GetElementIdValue(room.Level.Id)),
                Openings = openings.TryGetValue(key, out var o) ? o : new List<RoomOpening>(),
                Fixtures = fixtures.TryGetValue(key, out var f) ? f : new List<RoomFixture>(),
                Adjacent = neighbours.TryGetValue(key, out var n) ? n.ToList() : new List<string>()
            };
            if (room.Area > 0)
            {
                foreach (var loop in room.GetBoundarySegments(options) ?? new List<IList<BoundarySegment>>())
                {
                    var points = new List<P2>();
                    foreach (var seg in loop)
                    {
                        var curve = seg.GetCurve();
                        var pts = curve is Line ? new List<XYZ> { curve.GetEndPoint(0) } : curve.Tessellate().Take(Math.Max(1, curve.Tessellate().Count - 1)).ToList();
                        points.AddRange(pts.Select(p => new P2(p.X * Mm, p.Y * Mm)));
                        if (levelZ != null && !levelZ.ContainsKey(room.UniqueId)) levelZ[room.UniqueId] = curve.GetEndPoint(0).Z;
                    }
                    if (points.Count >= 3) info.Loops.Add(points);
                }
            }
            if (levels != null && room.Level != null) levels[room.UniqueId] = room.Level.Id;
            result.Add(info);
        }
        return result;
    }

    private static ReferenceSheet? ReadSheet(Document doc, ViewSheet sheet, out string? problem)
    {
        problem = null;
        var titleBlock = new FilteredElementCollector(doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType().OfType<FamilyInstance>().FirstOrDefault();
        if (titleBlock == null) { problem = $"{sheet.SheetNumber} has no title block: there is no paper to learn from."; return null; }
        var tbBox = titleBlock.get_BoundingBox(sheet);
        var reference = new ReferenceSheet
        {
            Id = ToolHelpers.GetElementIdValue(sheet.Id), UniqueId = sheet.UniqueId, Number = sheet.SheetNumber, Name = sheet.Name,
            TitleBlockType = titleBlock.Symbol.FamilyName + ": " + titleBlock.Symbol.Name,
            Paper = new Rect2(tbBox.Min.X * Mm, tbBox.Min.Y * Mm, tbBox.Max.X * Mm, tbBox.Max.Y * Mm)
        };
        foreach (var vpId in sheet.GetAllViewports())
        {
            if (doc.GetElement(vpId) is not Viewport vp || doc.GetElement(vp.ViewId) is not View view) continue;
            var item = new SheetViewport
            {
                ViewId = ToolHelpers.GetElementIdValue(view.Id), ViewName = view.Name, ViewType = view.ViewType.ToString(),
                Scale = view.Scale, Box = SheetBoxes.Crop(vp, view),
                Template = view.ViewTemplateId != ElementId.InvalidElementId ? doc.GetElement(view.ViewTemplateId)?.Name : null,
                Family = (doc.GetElement(view.GetTypeId()) as ViewFamilyType)?.Name
            };
            if (view is ViewSection)
            {
                var look = -view.ViewDirection;
                var flat = new XYZ(look.X, look.Y, 0);
                if (flat.GetLength() > 0.9) { flat = flat.Normalize(); item.ViewDirection = new P2(flat.X, flat.Y); }
            }
            reference.Viewports.Add(item);
        }
        foreach (var e in new FilteredElementCollector(doc, sheet.Id).WhereElementIsNotElementType())
        {
            string? kind = e switch
            {
                ScheduleSheetInstance s => s.IsTitleblockRevisionSchedule ? "revisionSchedule" : "schedule",
                TextNote => "text",
                _ when e.Category != null && ToolHelpers.GetElementIdValue(e.Category.Id) == (long)BuiltInCategory.OST_RasterImages => "image",
                _ => null
            };
            if (kind == null) continue;
            var bb = e.get_BoundingBox(sheet);
            if (bb == null) continue;
            reference.Content.Add(new SheetContent { Kind = kind, Box = new Rect2(bb.Min.X * Mm, bb.Min.Y * Mm, bb.Max.X * Mm, bb.Max.Y * Mm) });
        }
        return reference;
    }

    /// <summary>How far each reference view's crop reaches beyond the room (model mm).</summary>
    private static void FillCropMargins(Document doc, ViewSheet sheet, ReferenceSheet reference, RoomInfo room)
    {
        if (room.Loops.Count == 0) return;
        var all = room.Loops.SelectMany(l => l).ToList();
        double minX = all.Min(p => p.X), maxX = all.Max(p => p.X), minY = all.Min(p => p.Y), maxY = all.Max(p => p.Y);
        foreach (var vp in reference.Viewports)
        {
            if (doc.GetElement(ToolHelpers.ToElementId(vp.ViewId)) is not View view || !view.CropBoxActive) continue;
            var crop = view.CropBox;
            if (view is ViewPlan)
            {
                var a = crop.Transform.OfPoint(crop.Min); var b = crop.Transform.OfPoint(crop.Max);
                var margins = new[] { minX - Math.Min(a.X, b.X) * Mm, Math.Max(a.X, b.X) * Mm - maxX, minY - Math.Min(a.Y, b.Y) * Mm, Math.Max(a.Y, b.Y) * Mm - maxY };
                vp.CropMargin = Math.Max(0, Math.Round(margins.Average() / 10) * 10);
            }
            else if (view is ViewSection)
                vp.CropMargin = Math.Max(0, Math.Round(((crop.Max.Y - crop.Min.Y) * Mm - room.Height) / 2 / 10) * 10);
        }
    }

    private static Room? GuessRoom(Document doc, ViewSheet sheet, List<string> notes)
    {
        foreach (var vpId in sheet.GetAllViewports())
        {
            if (doc.GetElement(vpId) is not Viewport vp || doc.GetElement(vp.ViewId) is not ViewPlan plan) continue;
            var rooms = new FilteredElementCollector(doc, plan.Id).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>()
                .Where(r => r.Area > 0).OrderByDescending(r => r.Area).ToList();
            if (rooms.Count == 0) continue;
            if (rooms.Count > 1) notes.Add($"the plan shows {rooms.Count} rooms: took the largest, {rooms[0].Number} {RoomName(rooms[0])}; pass room if it is another");
            return rooms[0];
        }
        return null;
    }

    internal static ViewSheet? FindSheet(Document doc, JToken? token)
    {
        if (token == null) return null;
        var text = token.ToString();
        if (long.TryParse(text, out var id) && doc.GetElement(ToolHelpers.ToElementId(id)) is ViewSheet byId) return byId;
        return new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
            .FirstOrDefault(s => string.Equals(s.SheetNumber, text, StringComparison.OrdinalIgnoreCase));
    }

    private static Room? FindRoom(Document doc, JToken? token)
    {
        if (token == null) return null;
        var text = token.ToString();
        if (long.TryParse(text, out var id)) return doc.GetElement(ToolHelpers.ToElementId(id)) as Room;
        return doc.GetElement(text) as Room;
    }

    /// <summary>The model's identity (cloud, central, path; an unsaved model's lasts this session).</summary>
    internal static string ModelKey(Document doc, CortexSession session) => ModelIdentity.Resolve(doc, session).Key;

    private static string Hash(string text)
    {
        using var sha = SHA256.Create();
        return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(text)).Take(6).Select(b => b.ToString("x2")));
    }
}
