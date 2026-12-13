using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.Annotations;

/// <summary>
/// Edits existing text notes: text, type, position, width and alignment per note, or a find and
/// replace across a view or the model that keeps the notes' formatting.
/// </summary>
[ToolSafety(false, false)]
public class EditTextNotesTool : ICortexTool
{
    public string Name => "edit_text_notes";
    public string Category => "Annotations";
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "Edit text notes: text, type, position, width, alignment; or find and replace in a view or the model.";

    private const double Mm = GeometryTools.Mm;
    private const int MaxListed = 50;

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");

        var notes = input["notes"] as JArray;
        var find = input["find"]?.Value<string>();
        if ((notes == null || notes.Count == 0) == string.IsNullOrEmpty(find))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "Give either notes or find",
                suggestion: "notes: [{id, text?, type?, position?:[x,y], width?, align?}]; or find + replace (+ viewId).");

        try
        {
            using var tx = new Transaction(doc, "RevitFlux: Edit Text Notes");
            var failures = TransactionFailureHandling.SuppressWarnings(tx);
            tx.Start();
            var result = notes != null && notes.Count > 0 ? EditNotes(doc, notes) : Replace(doc, input, find!);
            var dryRun = input["dryRun"]?.Value<bool>() == true;
            if (dryRun || !result.Success)
            {
                tx.RollBack();
                return result;
            }
            if (tx.Commit() != TransactionStatus.Committed)
                return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed,
                    $"Revit rolled back the text changes: {TransactionFailureHandling.Describe(failures)}");
            return result;
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"edit_text_notes failed: {ex.Message}");
        }
    }

    private static CortexResult<object> EditNotes(Document doc, JArray specs)
    {
        var types = new FilteredElementCollector(doc).OfClass(typeof(TextNoteType)).Cast<TextNoteType>().ToList();
        var failed = new List<object>();
        int edited = 0;
        foreach (var spec in specs.OfType<JObject>())
        {
            var id = spec["id"]?.Value<long>() ?? 0;
            if (doc.GetElement(ToolHelpers.ToElementId(id)) is not TextNote note)
            {
                failed.Add(new { id, reason = "not a text note" });
                continue;
            }
            try
            {
                if (spec["type"] is JToken typeToken)
                {
                    var type = typeToken.Type == JTokenType.Integer
                        ? types.FirstOrDefault(t => ToolHelpers.GetElementIdValue(t.Id) == typeToken.Value<long>())
                        : types.FirstOrDefault(t => t.Name.Equals(typeToken.Value<string>(), StringComparison.OrdinalIgnoreCase));
                    if (type == null)
                    {
                        failed.Add(new { id, reason = $"no text type '{typeToken}'. Some: {string.Join(", ", types.Select(t => t.Name).Take(8))}" });
                        continue;
                    }
                    note.ChangeTypeId(type.Id);
                }
                if (spec["text"] != null) note.Text = spec["text"]!.Value<string>() ?? "";
                if (spec["width"] != null) note.Width = spec["width"]!.Value<double>() / Mm;
                if (spec["align"]?.Value<string>() is string align)
                    note.HorizontalAlignment = align.ToLowerInvariant() switch
                    {
                        "center" => HorizontalTextAlignment.Center,
                        "right" => HorizontalTextAlignment.Right,
                        _ => HorizontalTextAlignment.Left,
                    };
                // Last: width and alignment move the anchor point, so a position set earlier shifts.
                if (spec["position"] is JArray p && p.Count >= 2)
                    note.Coord = new XYZ(p[0].Value<double>() / Mm, p[1].Value<double>() / Mm,
                        p.Count >= 3 ? p[2].Value<double>() / Mm : note.Coord.Z);
                edited++;
            }
            catch (Exception ex)
            {
                failed.Add(new { id, reason = ex.Message });
            }
        }
        return CortexResult<object>.Ok(new
        {
            edited,
            failed = failed.Count > 0 ? failed : null,
            note = specs.Any(s => s["text"] != null) ? "text replaces the whole note, formatting included; find/replace keeps formatting" : null,
        });
    }

    // FormattedText keeps bold, lists and other formatting outside the replaced range.
    private static CortexResult<object> Replace(Document doc, JObject input, string find)
    {
        var replace = input["replace"]?.Value<string>() ?? "";
        var matchCase = input["matchCase"]?.Value<bool>() ?? false;
        var wholeWord = input["wholeWord"]?.Value<bool>() ?? false;
        var viewIdValue = input["viewId"]?.Value<long>() ?? 0;

        var collector = viewIdValue > 0
            ? new FilteredElementCollector(doc, ToolHelpers.ToElementId(viewIdValue))
            : new FilteredElementCollector(doc);
        var listed = new List<object>();
        int notesChanged = 0, replacements = 0;
        foreach (var note in collector.OfClass(typeof(TextNote)).Cast<TextNote>())
        {
            var text = note.GetFormattedText();
            int count = 0, start = 0;
            var before = note.Text;
            while (count < 1000)
            {
                var range = text.Find(find, start, matchCase, wholeWord);
                if (range == null || range.Length == 0) break;
                text.SetPlainText(range, replace);
                start = range.Start + replace.Length;
                count++;
            }
            if (count == 0) continue;
            note.SetFormattedText(text);
            notesChanged++;
            replacements += count;
            if (listed.Count < MaxListed)
                listed.Add(new { id = ToolHelpers.GetElementIdValue(note.Id), before = Trim(before), after = Trim(note.Text) });
        }
        return CortexResult<object>.Ok(new
        {
            dryRun = input["dryRun"]?.Value<bool>() == true ? true : (bool?)null,
            notesChanged,
            replacements,
            notes = listed,
            listedOnly = notesChanged > listed.Count ? listed.Count : (int?)null,
        });
    }

    private static string Trim(string s)
    {
        s = s.TrimEnd('\r', '\n');
        return s.Length > 120 ? s.Substring(0, 117) + "..." : s;
    }
}
