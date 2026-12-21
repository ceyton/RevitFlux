using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Packages;
using RevitFlux.Core.Results;
using RevitFlux.Core.Security;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tasks;
using RevitFlux.Core.Tools;
using RevitFlux.Core.Workflows;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Sheets;

/// <summary>
/// "Make the sheets of this unit for the other units." Keeps the units of a model (outline, front, type), learns
/// the sheets of one finished unit, and makes them for other units, one undo step each. Never changes a sheet
/// somebody edited; what it does not make (tags, dimensions, hand drawn details) is on the check list.
/// </summary>
[ToolSafety(false, false)]
public class UnitPackageTool : ICortexTool
{
    public string Name => "unit_package";
    public string Category => "Sheets";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "The sheets of one finished tenant unit, made for other units: outlines from links, turned and mirrored units, schedules, sections, check list.";

    private static UnitStore Store => new UnitStore();

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var (doc, error) = ToolHelpers.RequireDocument(session);
        if (doc == null) return error!;
        var action = (input["action"]?.ToString() ?? "plan").Trim().ToLowerInvariant();
        try
        {
            var model = DrawingPackageTool.ModelKey(doc, session);
            switch (action)
            {
                case "list": return CortexResult<object>.Ok(new JObject { ["sets"] = new JArray(Store.List()), ["units"] = Store.Book(model).Units.Count });
                case "units": return Units(model, Store.Book(model));
                case "set": return SetUnits(doc, input, model);
                case "remove": return Remove(input, model);
                case "learn": return Learn(doc, input, model);
                case "change": return WithSet(input, model, s => Change(s, input));
                case "approve": return WithSet(input, model, s => Approve(s, session));
                case "plan":
                case "review": return Plan(doc, input, model, action == "review");
                case "apply": return Apply(doc, input, session, model);
                case "check": return Check(doc, input, model);
                case "delete":
                    var name = input["name"]?.ToString() ?? "";
                    return Store.Delete(name) ? CortexResult<object>.Ok(new JObject { ["deleted"] = name }) : Fail($"No set named '{name}'.");
                default:
                    return Fail($"Unknown action '{action}'. Use list | units | set | remove | learn | change | approve | plan | apply | review | check | delete.");
            }
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"unit_package {action} failed: {ex.Message}");
        }
    }

    private static CortexResult<object> Fail(string message) => CortexResult<object>.Fail(CortexErrorCode.InvalidInput, message);

    // ---------- units ----------

    private static CortexResult<object> Units(string model, UnitBook book)
    {
        var units = book.Units.Values.OrderBy(u => u.Number, StringComparer.OrdinalIgnoreCase).ToList();
        if (units.Count == 0)
            return CortexResult<object>.Ok(new JObject { ["units"] = new JArray(), ["next"] = "Add units with set: ids of rooms or areas (linkInstanceId for a linked model), or an outline." });
        var folder = WorkFolders.Images;
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, $"units-{DateTime.Now:yyyyMMdd-HHmmss}.svg");
        File.WriteAllText(file, UnitMap.Svg(units));
        return CortexResult<object>.Ok(new JObject
        {
            ["units"] = new JArray(units.Select(u =>
            {
                var frame = UnitFrame.Of(u, out var problem);
                return new JObject
                {
                    ["number"] = u.Number, ["name"] = u.Name, ["level"] = u.Level, ["set"] = u.Set, ["front"] = u.Front, ["mirrored"] = u.Mirrored,
                    ["widthMm"] = frame == null ? null : (JToken)Math.Round(frame.Width), ["depthMm"] = frame == null ? null : (JToken)Math.Round(frame.Depth),
                    ["from"] = u.Source == null ? "outline" : u.Link == null ? "model" : "link", ["problem"] = problem,
                    ["made"] = book.Records.ContainsKey(u.Number)
                };
            })),
            ["map"] = file,
            ["next"] = "Show the user the map (thick line = front) before making anything."
        });
    }

    private static CortexResult<object> SetUnits(Document doc, JObject input, string model)
    {
        if (input["units"] is not JArray { Count: > 0 } rows)
            return Fail("units is required: [{id, linkInstanceId?, number?, name?, front, mirrored?, set?, level?} or {number, outline:[[x,y],...], front, level}].");
        var book = Store.Book(model);
        var ready = new Dictionary<string, UnitInfo>(StringComparer.OrdinalIgnoreCase);
        var failed = new JArray();
        foreach (var row in rows)
        {
            try
            {
                if (row is not JObject spec) throw new InvalidOperationException("must be an object");
                var unit = One(doc, spec, book);
                if (ready.ContainsKey(unit.Number)) throw new InvalidOperationException($"number {unit.Number} is given twice");
                ready[unit.Number] = unit;
            }
            catch (Exception ex) { failed.Add(new JObject { ["unit"] = (row as JObject)?["number"] ?? (row as JObject)?["id"], ["why"] = ex.Message }); }
        }
        if (ready.Count == 0) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No unit was kept: " + string.Join("; ", failed.Select(f => $"{f["unit"]}: {f["why"]}")));
        Store.Update(model, b => { foreach (var u in ready.Values) { Drop(b.Units, u.Number); b.Units[u.Number] = u; } });
        var body = new JObject { ["kept"] = new JArray(ready.Keys) };
        var open = ready.Values.Select(u => (u.Number, Why: UnitFrame.Of(u, out var p) == null ? p : u.Set == null ? "has no set yet (none is needed for a sample)" : u.Level.Length == 0 ? "has no level" : null)).Where(x => x.Why != null).ToList();
        if (open.Count > 0) body["open"] = new JArray(open.Select(x => $"{x.Number} {x.Why}"));
        if (failed.Count > 0) { body["success"] = false; body["outcome"] = "partial"; body["failed"] = failed; }
        body["next"] = "units shows them on a map to check with the user.";
        return CortexResult<object>.Ok(body);
    }

    private static void Drop(Dictionary<string, UnitInfo> units, string number)
    {
        foreach (var key in units.Keys.Where(k => string.Equals(k, number, StringComparison.OrdinalIgnoreCase)).ToList()) units.Remove(key);
    }

    private static UnitInfo One(Document doc, JObject spec, UnitBook book)
    {
        UnitInfo unit;
        if (spec["id"] is { Type: not JTokenType.Null } id)
        {
            RevitLinkInstance? link = null;
            var source = doc;
            if (spec["linkInstanceId"] is { Type: not JTokenType.Null } linkId)
            {
                link = Spec.Get(doc, linkId) as RevitLinkInstance ?? throw new InvalidOperationException($"{linkId} is not a Revit link");
                source = link.GetLinkDocument() ?? throw new InvalidOperationException($"link '{link.Name}' is not loaded");
            }
            var element = Spec.Get(source, id) ?? throw new InvalidOperationException($"there is no element {id}" + (link != null ? " in the link" : ""));
            unit = UnitReader.Read(doc, element.UniqueId, link?.UniqueId);
        }
        else if (spec["outline"] is JArray corners)
        {
            var points = CropShape.Corners(corners.Select(c => c is JArray { Count: >= 2 } p ? new P2(p[0].Value<double>(), p[1].Value<double>()) : throw new InvalidOperationException("outline must be [[x, y], ...] in mm")).ToList(), out var problem);
            unit = new UnitInfo { Outline = points ?? throw new InvalidOperationException("outline: " + problem!.Replace("a crop shape", "it")) };
        }
        else
        {
            var number = spec["number"]?.ToString() ?? "";
            unit = Find(book, number) ?? throw new InvalidOperationException("give id (room, area or filled region) or outline for a new unit");
        }
        if (spec["number"]?.ToString() is { Length: > 0 } given) unit.Number = given.Trim();
        if (unit.Number.Length == 0) throw new InvalidOperationException("number is required: the element has none");
        // What was told before stays when an outline is read again.
        if (Find(book, unit.Number) is { } old && !ReferenceEquals(old, unit))
        {
            if (unit.Name.Length == 0) unit.Name = old.Name;
            unit.Front ??= old.Front; unit.Mirrored = old.Mirrored; unit.Set = old.Set;
            if (unit.Level.Length == 0) unit.Level = old.Level;
        }
        if (spec["name"] is { Type: not JTokenType.Null } name) unit.Name = name.ToString();
        if (spec["mirrored"]?.Value<bool?>() is bool mirrored) unit.Mirrored = mirrored;
        if (spec["set"] is { Type: not JTokenType.Null } set)
            unit.Set = Store.List().FirstOrDefault(s => string.Equals(s, set.ToString(), StringComparison.OrdinalIgnoreCase)) ?? set.ToString();
        if (spec["front"] is { Type: not JTokenType.Null } front) unit.Front = Front(front);
        if (spec["level"]?.ToString() is { Length: > 0 } level) unit.Level = UnitReader.Level(doc, level)?.Name ?? throw new InvalidOperationException($"there is no level '{level}'");
        return unit;
    }

    private static double Front(JToken token)
    {
        if (token is JArray { Count: 2 } d) return ViewAim.Degrees(new P2(d[0].Value<double>(), d[1].Value<double>()));
        if (token.Type is JTokenType.Integer or JTokenType.Float) return token.Value<double>();
        return ViewAim.Named(token.ToString()) is { } aim ? ViewAim.Degrees(aim.Look)
            : throw new InvalidOperationException("front must be north, south, east, west, degrees from X, or [x, y]");
    }

    private static UnitInfo? Find(UnitBook book, string number) => book.Units.Values.FirstOrDefault(u => string.Equals(u.Number, number.Trim(), StringComparison.OrdinalIgnoreCase));

    private static CortexResult<object> Remove(JObject input, string model)
    {
        var numbers = Named(input);
        if (numbers.Count == 0) return Fail("units is required: the numbers to take off the list.");
        var book = Store.Book(model);
        var unknown = numbers.Where(n => Find(book, n) == null).ToList();
        if (unknown.Count > 0) return Fail($"Not on the list: {string.Join(", ", unknown)}.");
        Store.Update(model, b => { foreach (var n in numbers) Drop(b.Units, n); });
        return CortexResult<object>.Ok(new JObject { ["removed"] = new JArray(numbers), ["note"] = "Sheets already made stay in the model." });
    }

    /// <summary>The unit numbers of units:["12", ...] or [{number}].</summary>
    private static List<string> Named(JObject input) => (input["units"] as JArray)?.Select(u => (u is JObject o ? o["number"] : u)?.ToString().Trim() ?? "").Where(n => n.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? new List<string>();

    // ---------- learn ----------

    private static CortexResult<object> Learn(Document doc, JObject input, string model)
    {
        var name = input["name"]?.ToString().Trim() ?? "";
        if (!PackageStore.ValidName(name)) return Fail("name is required: letters, digits, space, . - ( ) _ (up to 80).");
        var book = Store.Book(model);
        var unit = Find(book, input["unit"]?.ToString() ?? "");
        if (unit == null) return Fail("unit is required: the number of the finished unit, added before with set.");
        if (input["sheets"] is not JArray { Count: > 0 } tokens) return Fail("sheets is required: ids or numbers of the unit's finished sheets, in order.");
        Refresh(doc, unit, out var unread);
        if (unread != null) return Fail($"Unit {unit.Number}: {unread}.");
        var frame = UnitFrame.Of(unit, out var problem);
        if (frame == null) return Fail($"Unit {unit.Number} {problem}.");
        var level = UnitReader.Level(doc, unit.Level);
        if (level == null) return Fail($"Unit {unit.Number} has no level of this model.");

        var sheets = tokens.Select(t => (Token: t.ToString(), Sheet: DrawingPackageTool.FindSheet(doc, t))).ToList();
        var missing = sheets.Where(s => s.Sheet == null).Select(s => s.Token).ToList();
        if (missing.Count > 0) return Fail($"No sheet: {string.Join(", ", missing)}.");
        if (sheets.GroupBy(s => s.Sheet!.UniqueId).Any(g => g.Count() > 1)) return Fail("A sheet is given twice.");

        var set = new UnitSet { Name = name, Model = model, Sample = unit };
        for (var i = 0; i < sheets.Count; i++) set.Sheets.Add(UnitReader.Sheet(doc, sheets[i].Sheet!, i + 1, frame, level.ProjectElevation));
        var notes = new List<string>();
        var old = Store.Load(name);
        if (old != null && old.Model == model)
        {
            // Learned again: what the user decided stays.
            foreach (var sheet in set.Sheets)
                if (old.Sheets.FirstOrDefault(s => s.Uid == sheet.Uid) is { } was)
                {
                    if (!sheet.NumberPattern.Contains("{unit}")) sheet.NumberPattern = was.NumberPattern;
                    foreach (var item in sheet.Items)
                        if (was.Items.FirstOrDefault(i => i.ByUser && i.Uids.Intersect(item.Uids).Any()) is { } decided && Possible(item, decided.Kind) == null)
                        { item.Kind = decided.Kind; item.Why = decided.Why; item.ByUser = true; }
                }
            notes.Add("kinds the user set before are kept; approve the set again");
        }
        else if (old != null) return Fail($"A set named '{name}' was learned in another model: use another name, or delete it first.");
        Store.Save(set);
        var body = Describe(set);
        if (notes.Count > 0) body["notes"] = new JArray(notes);
        body["next"] = "Show the user the table: change corrects a kind (shared, moved, context, filtered, manual) or a name pattern; then approve.";
        return CortexResult<object>.Ok(body);
    }

    private static JObject Describe(UnitSet set) => new JObject
    {
        ["name"] = set.Name, ["sample"] = set.Sample.Number, ["approved"] = set.IsApproved,
        ["sheets"] = new JArray(set.Sheets.Select((s, i) => new JObject { ["sheet"] = (i + 1).ToString(), ["number"] = s.Number, ["numberPattern"] = s.NumberPattern, ["namePattern"] = s.NamePattern })),
        ["items"] = new JArray(set.Items.Select(i => new JObject { ["key"] = i.Key, ["what"] = i.What, ["name"] = i.Name, ["kind"] = i.Kind, ["why"] = i.Why, ["newName"] = i.Kind is UnitKinds.Moved or UnitKinds.Context or UnitKinds.Filtered ? i.NamePattern : null }))
    };

    private static CortexResult<object> WithSet(JObject input, string model, Func<UnitSet, CortexResult<object>> then)
    {
        var set = Store.Load(input["name"]?.ToString() ?? "");
        if (set == null) return CortexResult<object>.Fail(CortexErrorCode.ElementNotFound, Store.List() is { Count: > 0 } known ? $"No such set. Known: {string.Join(", ", known)}." : "No set yet: learn the sheets of a finished unit first.");
        return set.Model != model ? Fail($"'{set.Name}' was learned in another model.") : then(set);
    }

    /// <summary>Null when a thing can have this kind, else why not.</summary>
    private static string? Possible(UnitItem item, string kind) => !UnitKinds.For(item.What).Contains(kind) ? $"a {item.What} can be {string.Join(" or ", UnitKinds.For(item.What))}"
        : kind == UnitKinds.Moved && item.Rule == null ? "its view is not cropped, so there is no place to learn" : null;

    private static CortexResult<object> Change(UnitSet set, JObject input)
    {
        if (input["changes"] is not JArray { Count: > 0 } changes) return Fail("changes is required: [{key:'2.3', kind?, newName?}] for an item, [{key:'2', numberPattern?, namePattern?}] for a sheet.");
        foreach (var token in changes)
        {
            var c = token as JObject;
            var key = c?["key"]?.ToString() ?? "";
            if (int.TryParse(key, out var n) && n >= 1 && n <= set.Sheets.Count)
            {
                if (c!["numberPattern"]?.ToString() is { Length: > 0 } number) set.Sheets[n - 1].NumberPattern = number;
                if (c["namePattern"]?.ToString() is { Length: > 0 } title) set.Sheets[n - 1].NamePattern = title;
                continue;
            }
            var item = set.Items.FirstOrDefault(i => i.Key == key);
            if (item == null) return Fail($"No item or sheet '{key}': nothing was changed.");
            if (c!["kind"]?.ToString().ToLowerInvariant() is { Length: > 0 } kind)
            {
                if (Possible(item, kind) is string no) return Fail($"{key}: {no}. Nothing was changed.");
                if (item.Kind != kind) item.Why = "set by the user";
                item.Kind = kind; item.ByUser = true;
            }
            if (c["newName"]?.ToString() is { Length: > 0 } name)
            {
                if (!name.Contains("{unit}")) return Fail($"{key}: newName must hold {{unit}}, because Revit allows a view name once. Nothing was changed.");
                item.NamePattern = name;
            }
        }
        Store.Save(set);
        return CortexResult<object>.Ok(Describe(set));
    }

    private static CortexResult<object> Approve(UnitSet set, CortexSession session)
    {
        if (set.IsApproved) return CortexResult<object>.Ok(new JObject { ["approved"] = set.Name });
        var kinds = string.Join(", ", set.Items.GroupBy(i => i.Kind).OrderBy(g => g.Key).Select(g => $"{g.Count()} {g.Key}"));
        // The user approves in Revit: the assistant cannot approve a set on its own.
        if (!session.RequestConfirmation($"approve the unit set '{set.Name}'", 1, $"{set.Sheets.Count} sheet(s) like unit {set.Sample.Number}: {kinds}. Manual things are never copied.", critical: true))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Not approved: nothing changed.");
        set.Approved = set.Digest();
        Store.Save(set);
        return CortexResult<object>.Ok(new JObject { ["approved"] = set.Name, ["next"] = "plan." });
    }

    // ---------- plan ----------

    /// <summary>Reads the outline again where it came from; the number, name, front and type stay as told.</summary>
    private static void Refresh(Document doc, UnitInfo unit, out string? unread)
    {
        unread = null;
        if (unit.Source == null) return;
        try { unit.Outline = UnitReader.Read(doc, unit.Source, unit.Link).Outline; }
        catch (InvalidOperationException ex) { unread = ex.Message; }
    }

    private sealed class Snapshot
    {
        public List<(PlannedUnit Plan, UnitSet? Set)> Units = new List<(PlannedUnit, UnitSet?)>();
        public UnitBook Book = null!;
        public string Digest = "";
    }

    private static Snapshot Build(Document doc, List<string> only, string? setName, string model, bool madeOnly, out string? problem)
    {
        problem = null;
        var snap = new Snapshot { Book = Store.Book(model) };
        var unknown = only.Where(n => Find(snap.Book, n) == null).ToList();
        if (unknown.Count > 0) { problem = $"Not on the list of units: {string.Join(", ", unknown)}. Add them with set."; return snap; }
        var units = snap.Book.Units.Values.Where(u => only.Count == 0 || only.Contains(u.Number, StringComparer.OrdinalIgnoreCase))
            .Where(u => setName == null || only.Count > 0 || string.Equals(u.Set, setName, StringComparison.OrdinalIgnoreCase))
            .Where(u => !madeOnly || snap.Book.Records.ContainsKey(u.Number)).OrderBy(u => u.Number, StringComparer.OrdinalIgnoreCase).ToList();

        var context = new UnitContext { Model = model, Exists = uid => doc.GetElement(uid) != null, StateOf = m => UnitReader.State(doc, m) };
        foreach (var v in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>())
            if (v is ViewSheet sheet) context.SheetNumbers.Add(sheet.SheetNumber); else context.ViewNames.Add(v.Name);
        foreach (var l in new FilteredElementCollector(doc).OfClass(typeof(Level))) context.Levels.Add(l.Name);

        var sets = new Dictionary<string, UnitSet?>(StringComparer.OrdinalIgnoreCase);
        var samples = new HashSet<string>(Store.List().Select(Store.Load).Where(s => s != null && s.Model == model).Select(s => s!.Sample.Number), StringComparer.OrdinalIgnoreCase);
        var numbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var digests = new List<string>();
        foreach (var unit in units)
        {
            if (unit.Set == null && samples.Contains(unit.Number))
            {
                snap.Units.Add((new PlannedUnit { Unit = unit, Number = unit.Number, Status = UnitStatus.Sample }, null));
                continue;
            }
            var name = unit.Set ?? (only.Count > 0 ? setName : null) ?? "";
            if (!sets.TryGetValue(name, out var set)) sets[name] = set = Store.Load(name);
            if (set == null || set.Model != model)
            {
                var blocked = new PlannedUnit { Unit = unit, Number = unit.Number, Status = UnitStatus.Blocked };
                blocked.Why.Add(name.Length == 0 ? "has no set: say which sample it follows" : set == null ? $"set '{name}' is not learned yet" : $"set '{name}' belongs to another model");
                snap.Units.Add((blocked, null));
                continue;
            }
            Refresh(doc, unit, out var unread);
            if (unread != null) context.Unread[unit.Number] = unread;
            var record = snap.Book.Records.TryGetValue(unit.Number, out var r) ? r : null;
            var plan = UnitPlanner.Plan(set, unit, record, context, numbers);
            snap.Units.Add((plan, set));
            digests.Add(UnitPlanner.Digest(new[] { plan }, set, model));
        }
        snap.Digest = UnitStore.Hash(string.Join("|", digests));
        return snap;
    }

    private static JObject Row(PlannedUnit u, UnitSet? set, bool detail)
    {
        var row = new JObject { ["unit"] = u.Number, ["status"] = u.Status, ["set"] = set?.Name, ["sheets"] = u.Sheets.Count, ["views"] = u.Sheets.Sum(s => s.Items.Count(i => i.Name.Length > 0)) };
        row["why"] = u.Why.Count > 0 ? new JArray(u.Why) : null;
        row["notes"] = u.Notes.Count > 0 ? new JArray(u.Notes) : null;
        if (u.Sheets.Any(s => s.Edited)) row["edited"] = new JArray(u.Sheets.Where(s => s.Edited).Select(s => s.Made!.Number));
        if (detail)
            row["detail"] = new JArray(u.Sheets.Select(s => new JObject
            {
                ["number"] = s.Made?.Number ?? s.Number, ["name"] = s.Name,
                ["items"] = new JArray(s.Items.Select(i => new JObject { ["key"] = i.Key, ["kind"] = i.Item.Kind, ["name"] = i.Name.Length > 0 ? i.Name : i.Item.Name, ["box"] = i.Box.ToString() }))
            }));
        return row;
    }

    private static CortexResult<object> Plan(Document doc, JObject input, string model, bool review)
    {
        var snap = Build(doc, Named(input), input["name"]?.ToString(), model, review, out var problem);
        if (problem != null) return Fail(problem);
        var shown = review ? snap.Units.Where(u => u.Plan.Status != UnitStatus.Made || u.Plan.Sheets.Any(s => s.Edited) || u.Plan.Notes.Any(n => n.Contains("is gone"))).ToList() : snap.Units;
        var body = Summary(snap, shown, input["detail"]?.Value<bool?>() ?? false);
        var ready = snap.Units.Where(u => u.Plan.Status is UnitStatus.Ready or UnitStatus.Look or UnitStatus.Changed).ToList();
        if (ready.Count > 0)
        {
            var open = ready.Select(u => u.Set!).Where(s => !s.IsApproved).Select(s => s.Name).Distinct().ToList();
            body["next"] = open.Count > 0 ? $"Not approved yet: {string.Join(", ", open)}. approve asks the user in Revit."
                : "Show this to the user, then plan again with units = the ones to make and apply the same units with that planDigest. Start with one unit.";
        }
        if (review && shown.Count == 0) body["note"] = "No made unit changed and no made sheet was edited.";
        return CortexResult<object>.Ok(body);
    }

    private static JObject Summary(Snapshot snap, List<(PlannedUnit Plan, UnitSet? Set)> shown, bool detail)
    {
        const int max = 60;
        var body = new JObject
        {
            ["counts"] = JObject.FromObject(snap.Units.GroupBy(u => u.Plan.Status).ToDictionary(g => g.Key, g => g.Count())),
            ["units"] = new JArray(shown.Take(max).Select(u => Row(u.Plan, u.Set, detail)))
        };
        if (shown.Count > max) body["omitted"] = shown.Count - max;
        body["planDigest"] = snap.Digest;
        return body;
    }

    // ---------- apply ----------

    private static CortexResult<object> Apply(Document doc, JObject input, CortexSession session, string model)
    {
        var named = Named(input);
        if (named.Count == 0) return Fail("units is required: the numbers to make, as planned.");
        var snap = Build(doc, named, input["name"]?.ToString(), model, false, out var problem);
        if (problem != null) return Fail(problem);
        var report = CallReport.Current;
        if (report != null) report.TaskKey = "units:" + string.Join(",", named.Take(5));
        if (input["dryRun"]?.Value<bool?>() ?? true)
        {
            var preview = Summary(snap, snap.Units, true);
            preview["dryRun"] = true;
            report?.NoteStep(TaskStage.Preview, StepState.Done, $"{snap.Units.Count} unit(s); nothing changed yet");
            return CortexResult<object>.Ok(preview);
        }
        var given = input["planDigest"]?.ToString() ?? "";
        if (given != snap.Digest)
        {
            report?.NoteStep(TaskStage.Plan, StepState.Failed, "the model, the units or the set changed since the plan");
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, given.Length == 0 ? "planDigest is required: plan the same units first and show the user."
                : "This is not the plan that was shown: other units, or the model or the set changed since. Plan the same units again.");
        }
        var blocked = snap.Units.Where(u => u.Plan.Status == UnitStatus.Blocked).ToList();
        if (blocked.Count > 0) return Fail("Nothing was made. " + string.Join("; ", blocked.Select(u => $"{u.Plan.Number}: {string.Join(", ", u.Plan.Why)}")));
        var chosen = snap.Units.Where(u => u.Plan.Status is UnitStatus.Ready or UnitStatus.Look || (u.Plan.Status == UnitStatus.Changed && u.Plan.Sheets.Any(s => s.Made != null && !s.Edited))).ToList();
        if (chosen.Count == 0) return CortexResult<object>.Ok(new JObject { ["made"] = new JArray(), ["note"] = "Nothing to do: these units are made and up to date, or their sheets were edited by hand." });
        var open = chosen.Select(u => u.Set!).Where(s => !s.IsApproved).Select(s => s.Name).Distinct().ToList();
        if (open.Count > 0) return CortexResult<object>.Fail(CortexErrorCode.PermissionDenied, $"Not approved by the user yet: {string.Join(", ", open)}. Use approve.");

        // Someone else's work: the user syncs first.
        var held = UnitReader.Held(doc, chosen.SelectMany(u => u.Plan.Status == UnitStatus.Changed
            ? u.Plan.Sheets.Where(s => s.Made != null && !s.Edited).SelectMany(s => s.Made!.Views.Values.Append(s.Made.Uid))
            : u.Plan.Sheets.SelectMany(s => s.Items.Select(i => i.Item.ViewUid).Where(v => v.Length > 0).Append(s.Sheet.Uid))));
        if (held.Count > 0)
            return CortexResult<object>.Fail(CortexErrorCode.PermissionDenied, "Nothing was made: " + string.Join("; ", held.Take(10)) + (held.Count > 10 ? $"; and {held.Count - 10} more" : "") + ". Ask them to sync and release, then sync and plan again.");

        var scope = session.CurrentScope();
        var decision = scope == null ? null : session.Authority.Decide(new ChangeRequest
        {
            Operation = "unit_package", Scope = scope, Elements = chosen.Count,
            PlanId = "units:" + string.Join(",", chosen.Select(u => u.Plan.Number)), PlanRevision = 1, PlanDigest = snap.Digest
        }, session.CurrentScope());
        if (decision?.Verdict == AuthorityVerdict.Refused)
        {
            report?.NoteStep(TaskStage.Authorize, StepState.Failed, decision.Reason);
            return CortexResult<object>.Fail(CortexErrorCode.PermissionDenied, decision.Reason);
        }
        var updates = chosen.Count(u => u.Plan.Status == UnitStatus.Changed);
        if (decision?.Verdict == AuthorityVerdict.Allowed) report?.NoteApproval(decision.Reason);
        else if (!session.RequestConfirmation("make unit sheets", chosen.Count,
                $"{string.Join(", ", chosen.Take(10).Select(u => u.Plan.Number))}{(chosen.Count > 10 ? ", ..." : "")}: {chosen.Count - updates} new, {updates} updated. One undo step per unit; sheets edited by hand stay as they are."))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Cancelled: nothing changed.");

        var done = new JArray();
        var failed = new JArray();
        foreach (var (plan, set) in chosen)
        {
            var before = plan.Status == UnitStatus.Changed ? snap.Book.Records[plan.Number] : null;
            var record = new UnitMaker(doc, set!).Make(plan, before, out var failure);
            if (record == null) { failed.Add(new JObject { ["unit"] = plan.Number, ["why"] = failure }); continue; }
            Store.Update(model, b => b.Records[plan.Number] = record);
            var lines = Lines(plan, record);
            done.Add(new JObject
            {
                ["unit"] = plan.Number, ["did"] = before == null ? "made" : "updated",
                ["sheets"] = new JArray(plan.Sheets.Where(s => before == null || (s.Made != null && !s.Edited)).Select(s => s.Made?.Number ?? s.Number)),
                ["look"] = lines.Count(l => l.Todo == "look"), ["person"] = lines.Count(l => l.Todo == "person")
            });
        }
        report?.NoteStep(TaskStage.Execute, failed.Count == 0 ? StepState.Done : StepState.Failed, $"{done.Count} unit(s) made, {failed.Count} rolled back");
        if (done.Count > 0) report?.NoteStep(TaskStage.Verify, StepState.Done, "every view read back and measured on its sheet");
        if (done.Count == 0)
            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, "No unit was made: " + string.Join("; ", failed.Select(f => $"{f["unit"]}: {f["why"]}")));
        var body = new JObject { ["made"] = done, ["next"] = "check lists what is left for a person (tags, dimensions, hand drawn things) per sheet." };
        if (failed.Count > 0) { body["success"] = false; body["outcome"] = "partial"; body["failed"] = failed; }
        return CortexResult<object>.Ok(body);
    }

    private static List<CheckLine> Lines(PlannedUnit plan, UnitRecord record) =>
        record.Look.Where(l => !plan.Sheets.Any(s => s.Edited && s.Made!.Number == l.Sheet)).Concat(UnitPlanner.CheckList(plan)).ToList();

    private static CortexResult<object> Check(Document doc, JObject input, string model)
    {
        var snap = Build(doc, Named(input), input["name"]?.ToString(), model, true, out var problem);
        if (problem != null) return Fail(problem);
        if (snap.Units.Count == 0) return Fail("None of these units was made yet.");
        var all = snap.Units.SelectMany(u => Lines(u.Plan, snap.Book.Records[u.Plan.Number]).Select(l => new JObject
        {
            ["unit"] = u.Plan.Number, ["sheet"] = l.Sheet, ["todo"] = l.Todo, ["what"] = l.What, ["why"] = l.Why
        })).ToList();
        var body = Spec.Capped("lines", all, 200);
        body["units"] = snap.Units.Count;
        body["note"] = "look = made, check it; person = not made, somebody has to do it. sheet_compare shows whether other sheets changed.";
        return CortexResult<object>.Ok(body);
    }
}
