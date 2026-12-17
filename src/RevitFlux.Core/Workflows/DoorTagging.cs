using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace RevitFlux.Core.Workflows;

/// <summary>An axis-aligned rectangle in view coordinates (model millimetres in the view plane).</summary>
public readonly struct Rect2
{
    public Rect2(double minX, double minY, double maxX, double maxY)
    {
        MinX = Math.Min(minX, maxX); MinY = Math.Min(minY, maxY);
        MaxX = Math.Max(minX, maxX); MaxY = Math.Max(minY, maxY);
    }

    public double MinX { get; }
    public double MinY { get; }
    public double MaxX { get; }
    public double MaxY { get; }

    public static Rect2 Around(double cx, double cy, double w, double h) => new Rect2(cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2);

    /// <summary>Overlap with positive area; touching edges do not count.</summary>
    public bool Overlaps(Rect2 o) => MinX < o.MaxX && o.MinX < MaxX && MinY < o.MaxY && o.MinY < MaxY;

    public bool Inside(Rect2 o) => MinX >= o.MinX && MaxX <= o.MaxX && MinY >= o.MinY && MaxY <= o.MaxY;

    public override string ToString() => string.Format(CultureInfo.InvariantCulture, "[{0:0},{1:0} {2:0},{3:0}]", MinX, MinY, MaxX, MaxY);
}

/// <summary>Something already drawn in the view that a new tag must not cover.</summary>
public sealed class Occupant
{
    public Occupant(long id, string kind, Rect2 box) { Id = id; Kind = kind; Box = box; }
    public long Id { get; }
    /// <summary>tag, text, dimension, door, ...</summary>
    public string Kind { get; }
    public Rect2 Box { get; }
}

/// <summary>A door as seen in the view.</summary>
public sealed class DoorInView
{
    public long Id { get; set; }
    public string UniqueId { get; set; } = "";
    public string Category { get; set; } = "Doors";
    public string Family { get; set; } = "";
    /// <summary>Tag anchor: the door's location point in view coordinates (mm).</summary>
    public double X { get; set; }
    public double Y { get; set; }
    public bool Visible { get; set; } = true;
    /// <summary>Tags in this view that already reference the door.</summary>
    public List<long> TagIds { get; set; } = new List<long>();
}

/// <summary>The approved example: one tag the architect placed the way they want them.</summary>
public sealed class TagExample
{
    public long TagTypeId { get; set; }
    public string TagFamily { get; set; } = "";
    public string TagType { get; set; } = "";
    public string Category { get; set; } = "Doors";
    /// <summary>Head offset from the door anchor, in paper millimetres (scale independent).</summary>
    public double OffsetX { get; set; }
    public double OffsetY { get; set; }
    public bool Leader { get; set; }
    /// <summary>Head size on paper, millimetres.</summary>
    public double Width { get; set; } = 10;
    public double Height { get; set; } = 5;
    /// <summary>Scale of the view the example was taken from (50 for 1:50).</summary>
    public int Scale { get; set; }
    /// <summary>Door families the example covers; empty = any door.</summary>
    public List<string> Families { get; set; } = new List<string>();
}

/// <summary>The view the workflow runs in.</summary>
public sealed class TagView
{
    public long ViewId { get; set; }
    public string ViewName { get; set; } = "";
    public string ViewType { get; set; } = "FloorPlan";
    public int Scale { get; set; }
    /// <summary>Crop region in view coordinates (mm); null when the crop is off.</summary>
    public Rect2? Crop { get; set; }
    /// <summary>The tag type of the example is loaded in this model.</summary>
    public bool TagTypeAvailable { get; set; } = true;
    /// <summary>The open document's token: a plan made in one model never applies in another,
    /// even a copy with the same element ids and unique ids.</summary>
    public string DocumentToken { get; set; } = "";
}

public enum DoorTagStatus { Retained, Proposed, Unresolved, Skipped }

/// <summary>What the workflow will do for one door, and why.</summary>
public sealed class DoorTagItem
{
    public long DoorId { get; set; }
    public string UniqueId { get; set; } = "";
    public DoorTagStatus Status { get; set; }
    public string Reason { get; set; } = "";
    /// <summary>Proposed head centre (view mm), when proposed.</summary>
    public double? X { get; set; }
    public double? Y { get; set; }
    /// <summary>0 = the example's own offset; higher = an alternate position.</summary>
    public int? Candidate { get; set; }
    /// <summary>What blocked each candidate, when unresolved: occupant ids.</summary>
    public List<long> BlockedBy { get; set; } = new List<long>();
    public List<long> ExistingTags { get; set; } = new List<long>();
}

/// <summary>A reviewable proposal bound to its inputs by a digest.</summary>
public sealed class DoorTagPlan
{
    public string Digest { get; set; } = "";
    public long ViewId { get; set; }
    public TagExample Example { get; set; } = new TagExample();
    public List<DoorTagItem> Items { get; set; } = new List<DoorTagItem>();
    /// <summary>Problems that stop the whole workflow (missing tag type, wrong scale...).</summary>
    public List<string> Blockers { get; set; } = new List<string>();

    public IEnumerable<DoorTagItem> Of(DoorTagStatus s) => Items.Where(i => i.Status == s);
    public int Count(DoorTagStatus s) => Items.Count(i => i.Status == s);
    /// <summary>Nothing to write: an unchanged rerun.</summary>
    public bool NoChanges => Count(DoorTagStatus.Proposed) == 0;

    public string Summary() =>
        $"{Count(DoorTagStatus.Retained)} retained, {Count(DoorTagStatus.Proposed)} proposed, " +
        $"{Count(DoorTagStatus.Unresolved)} unresolved" +
        (Count(DoorTagStatus.Skipped) > 0 ? $", {Count(DoorTagStatus.Skipped)} skipped" : "");
}

/// <summary>The architect's explicit approval of some proposed items of one exact plan.</summary>
public sealed class DoorTagApproval
{
    public DoorTagApproval(string digest, IEnumerable<long> doorIds)
    {
        Digest = digest;
        DoorIds = new HashSet<long>(doorIds);
    }

    public string Digest { get; }
    public HashSet<long> DoorIds { get; }
}

/// <summary>A tag as read back from the model after creation.</summary>
public sealed class TagReadback
{
    public long TagId { get; set; }
    public long DoorId { get; set; }
    public long TagTypeId { get; set; }
    public long ViewId { get; set; }
    public bool Leader { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
}

/// <summary>
/// "Tag the untagged doors in this view using the approved example." Pure and deterministic:
/// the host reads the view into <see cref="DoorInView"/>, <see cref="Occupant"/> and
/// <see cref="TagView"/>; this plans, checks approvals and verifies what the host created.
/// </summary>
public static class DoorTagPlanner
{
    /// <summary>Gap between a tag and anything else, paper millimetres.</summary>
    public const double Clearance = 1.0;
    /// <summary>How far a placed head may be from the planned spot, paper millimetres.</summary>
    public const double PositionTolerance = 0.5;

    /// <summary>Head offsets tried in order, in units of the example offset and size.</summary>
    private static IEnumerable<(double x, double y)> Candidates(TagExample e)
    {
        var dx = e.OffsetX; var dy = e.OffsetY;
        yield return (dx, dy);                       // the example itself
        yield return (dx, -dy);                      // mirrored across the door
        yield return (-dx, dy);
        yield return (-dx, -dy);
        var side = e.Width + Clearance * 2;          // beside the door, either side
        yield return (side, 0);
        yield return (-side, 0);
        var far = Math.Abs(dy) + e.Height + Clearance; // one row further out
        yield return (dx, dy >= 0 ? far : -far);
        yield return (dx, dy >= 0 ? -far : far);
    }

    public static DoorTagPlan Plan(TagView view, TagExample example, IEnumerable<DoorInView> doors, IEnumerable<Occupant> occupied)
    {
        var plan = new DoorTagPlan { ViewId = view.ViewId, Example = example };
        if (!view.TagTypeAvailable) plan.Blockers.Add($"The tag type '{example.TagFamily}: {example.TagType}' is not loaded in this model");
        if (!string.Equals(example.Category, "Doors", StringComparison.OrdinalIgnoreCase))
            plan.Blockers.Add($"The example tags {example.Category}, not doors");
        if (view.Scale <= 0) plan.Blockers.Add("The view has no scale");
        else if (example.Scale > 0 && example.Scale != view.Scale)
            plan.Blockers.Add($"The example is at 1:{example.Scale} and this view is 1:{view.Scale}: offsets would not match on paper");

        var scale = view.Scale > 0 ? view.Scale : 1;
        var size = (w: example.Width * scale, h: example.Height * scale);
        var gap = Clearance * scale;
        var taken = occupied.ToList();
        var list = doors.OrderBy(d => d.Id).ToList();

        foreach (var door in list)
        {
            var item = new DoorTagItem { DoorId = door.Id, UniqueId = door.UniqueId, ExistingTags = door.TagIds.ToList() };
            plan.Items.Add(item);
            if (!string.Equals(door.Category, "Doors", StringComparison.OrdinalIgnoreCase)) { Skip(item, $"not a door ({door.Category})"); continue; }
            if (!door.Visible) { Skip(item, "not visible in this view"); continue; }
            if (view.Crop is Rect2 crop && !(new Rect2(door.X, door.Y, door.X, door.Y)).Inside(crop)) { Skip(item, "outside the crop region"); continue; }
            if (example.Families.Count > 0 && !example.Families.Contains(door.Family, StringComparer.OrdinalIgnoreCase))
            { Skip(item, $"family '{door.Family}' is not covered by the example"); continue; }
            if (door.TagIds.Count > 0)
            {
                item.Status = DoorTagStatus.Retained;
                item.Reason = door.TagIds.Count == 1 ? $"already tagged (tag {door.TagIds[0]})" : $"already tagged ({door.TagIds.Count} tags)";
                continue;
            }
            if (plan.Blockers.Count > 0) { item.Status = DoorTagStatus.Unresolved; item.Reason = "blocked: " + plan.Blockers[0]; continue; }

            var blockers = new SortedSet<long>();
            var index = 0;
            var placed = false;
            foreach (var (ox, oy) in Candidates(example))
            {
                var cx = door.X + ox * scale;
                var cy = door.Y + oy * scale;
                var head = Rect2.Around(cx, cy, size.w + 2 * gap, size.h + 2 * gap);
                var hits = taken.Where(o => o.Box.Overlaps(head)).Select(o => o.Id).ToList();
                var outside = view.Crop is Rect2 c && !Rect2.Around(cx, cy, size.w, size.h).Inside(c);
                if (hits.Count == 0 && !outside)
                {
                    item.Status = DoorTagStatus.Proposed;
                    item.X = Round(cx); item.Y = Round(cy); item.Candidate = index;
                    item.Reason = index == 0 ? "example position is free" : $"example position is taken; alternate {index} is free";
                    // Later proposals must not land on this one.
                    taken.Add(new Occupant(-door.Id, "proposed tag", Rect2.Around(cx, cy, size.w, size.h)));
                    placed = true;
                    break;
                }
                foreach (var h in hits) blockers.Add(h);
                index++;
            }
            if (!placed)
            {
                item.Status = DoorTagStatus.Unresolved;
                item.BlockedBy = blockers.ToList();
                item.Reason = blockers.Count > 0
                    ? $"no collision-free position: {index} positions tried, blocked by {string.Join(", ", blockers.Take(6))}"
                    : $"no position inside the crop region ({index} tried)";
            }
        }
        plan.Digest = DigestOf(view, example, list, occupied);
        return plan;
    }

    private static void Skip(DoorTagItem item, string why) { item.Status = DoorTagStatus.Skipped; item.Reason = why; }

    private static double Round(double v) => Math.Round(v, 3);

    /// <summary>
    /// Fingerprint of everything the plan was computed from. An approval names it; a changed
    /// view, example, door or occupant gives a new digest and the approval no longer applies.
    /// </summary>
    public static string DigestOf(TagView view, TagExample example, IEnumerable<DoorInView> doors, IEnumerable<Occupant> occupied)
    {
        var sb = new StringBuilder();
        string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
        sb.Append("doc:").Append(view.DocumentToken).Append("|v:").Append(view.ViewId).Append('|').Append(view.Scale).Append('|').Append(view.Crop?.ToString() ?? "-").Append('|').Append(view.TagTypeAvailable);
        sb.Append("|e:").Append(example.TagTypeId).Append('|').Append(F(example.OffsetX)).Append('|').Append(F(example.OffsetY))
          .Append('|').Append(example.Leader).Append('|').Append(F(example.Width)).Append('|').Append(F(example.Height))
          .Append('|').Append(string.Join(",", example.Families.OrderBy(f => f, StringComparer.OrdinalIgnoreCase)));
        foreach (var d in doors.OrderBy(d => d.Id))
            sb.Append("|d:").Append(d.Id).Append(',').Append(d.UniqueId).Append(',').Append(F(d.X)).Append(',').Append(F(d.Y))
              .Append(',').Append(d.Visible).Append(',').Append(d.Family).Append(',').Append(string.Join(";", d.TagIds.OrderBy(t => t)));
        foreach (var o in occupied.OrderBy(o => o.Id))
            sb.Append("|o:").Append(o.Id).Append(',').Append(o.Box.ToString());
        using var sha = SHA256.Create();
        return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString())).Take(12).Select(b => b.ToString("x2")));
    }

    /// <summary>
    /// The items an approval may apply, in door order, or why it may not: a stale plan, a door
    /// that is not a proposal, or an empty approval. Nothing outside the approval is ever applied.
    /// </summary>
    public static List<DoorTagItem> Approved(DoorTagPlan current, DoorTagApproval approval, out string? error)
    {
        error = null;
        if (approval.Digest != current.Digest)
        {
            error = "The view changed since this proposal was made: review the new proposal.";
            return new List<DoorTagItem>();
        }
        if (approval.DoorIds.Count == 0) { error = "Nothing was approved."; return new List<DoorTagItem>(); }
        var proposed = current.Of(DoorTagStatus.Proposed).ToDictionary(i => i.DoorId);
        var notProposed = approval.DoorIds.Where(id => !proposed.ContainsKey(id)).OrderBy(id => id).ToList();
        if (notProposed.Count > 0)
        {
            error = $"Not proposals of this plan: {string.Join(", ", notProposed)}. Only proposed doors can be approved.";
            return new List<DoorTagItem>();
        }
        return proposed.Values.Where(i => approval.DoorIds.Contains(i.DoorId)).OrderBy(i => i.DoorId).ToList();
    }

    /// <summary>
    /// Checks the tags the host created against the approved items: one tag per door, in the
    /// workflow's view, of the example's type and leader, at the planned spot, overlapping nothing.
    /// Returns the problems; empty means verified.
    /// </summary>
    public static List<string> Verify(DoorTagPlan plan, IReadOnlyList<DoorTagItem> applied, IEnumerable<TagReadback> tags,
        IEnumerable<Occupant> occupiedBefore, int viewScale)
    {
        var problems = new List<string>();
        var byDoor = tags.GroupBy(t => t.DoorId).ToDictionary(g => g.Key, g => g.ToList());
        var tol = PositionTolerance * viewScale;
        var size = (w: plan.Example.Width * viewScale, h: plan.Example.Height * viewScale);
        var before = occupiedBefore.ToList();
        foreach (var item in applied)
        {
            if (!byDoor.TryGetValue(item.DoorId, out var found) || found.Count == 0) { problems.Add($"door {item.DoorId}: no tag found"); continue; }
            if (found.Count > 1) problems.Add($"door {item.DoorId}: {found.Count} new tags, expected 1");
            var t = found[0];
            if (t.ViewId != plan.ViewId) problems.Add($"door {item.DoorId}: tag {t.TagId} is in view {t.ViewId}, not {plan.ViewId}");
            if (t.TagTypeId != plan.Example.TagTypeId) problems.Add($"door {item.DoorId}: tag {t.TagId} has type {t.TagTypeId}, not {plan.Example.TagTypeId}");
            if (t.Leader != plan.Example.Leader) problems.Add($"door {item.DoorId}: tag {t.TagId} leader is {(t.Leader ? "on" : "off")}");
            if (item.X is double x && item.Y is double y && (Math.Abs(t.X - x) > tol || Math.Abs(t.Y - y) > tol))
                problems.Add($"door {item.DoorId}: tag {t.TagId} is at ({t.X:0},{t.Y:0}), planned ({x:0},{y:0})");
            var head = Rect2.Around(t.X, t.Y, size.w, size.h);
            var hit = before.FirstOrDefault(o => o.Box.Overlaps(head));
            if (hit != null) problems.Add($"door {item.DoorId}: tag {t.TagId} overlaps {hit.Kind} {hit.Id}");
        }
        var unexpected = byDoor.Keys.Where(d => applied.All(i => i.DoorId != d)).OrderBy(d => d).ToList();
        if (unexpected.Count > 0) problems.Add($"tags were created for doors that were not approved: {string.Join(", ", unexpected)}");
        return problems;
    }
}
