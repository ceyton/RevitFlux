using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;

namespace RevitFlux.Tools.Utilities;

/// <summary>
/// Runs the specs of a create_*_based_element call one by one and tells what came of them:
/// nothing made is a failure, some made is "partial", and an element Revit rolled back is
/// never listed as created.
/// </summary>
public static class CreationReply
{
    public static CortexResult<object> Run(JArray specs, Action<JObject, List<long>, List<string>> create)
    {
        if (specs.Count == 0) return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "data is empty: nothing to create");
        var ids = new List<long>();
        var notes = new List<string>();
        var failed = 0;
        foreach (var spec in specs)
        {
            var before = ids.Count;
            try
            {
                if (spec is JObject o) create(o, ids, notes);
                else notes.Add("a spec must be an object");
            }
            catch (Exception ex)
            {
                // Its transaction was rolled back: whatever it listed is gone.
                ids.RemoveRange(before, ids.Count - before);
                notes.Add(ex.Message);
            }
            if (ids.Count == before) failed++;
        }
        if (ids.Count == 0)
            return CortexResult<object>.Fail(CortexErrorCode.TransactionFailed, "Nothing was created: " + string.Join("; ", notes));
        var reply = new JObject { ["createdElementIds"] = new JArray(ids) };
        if (failed > 0)
        {
            reply["success"] = false;
            reply["outcome"] = "partial";
            reply["failedCount"] = failed;
        }
        if (notes.Count > 0) reply["warnings"] = new JArray(notes);
        return CortexResult<object>.Ok(reply);
    }

    /// <summary>"OST_Walls", "Walls" or "Structural Framing".</summary>
    public static bool TryCategory(string? name, out BuiltInCategory category)
    {
        var plain = (name ?? "").Replace(".", "").Replace(" ", "");
        category = BuiltInCategory.INVALID;
        if (plain.Length == 0) return false;
        return (Enum.TryParse(plain, true, out category) || Enum.TryParse("OST_" + plain, true, out category))
               && category != BuiltInCategory.INVALID;
    }
}
