using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace RevitFlux.Tools.Utilities;

/// <summary>
/// Language-independent category resolution.
/// Accepts OST_ enum names, English friendly names, and localized display names.
/// </summary>
public static class CategoryResolver
{
    private static readonly Dictionary<string, BuiltInCategory> FriendlyNameMap =
        new Dictionary<string, BuiltInCategory>(StringComparer.OrdinalIgnoreCase)
        {
            { "Walls", BuiltInCategory.OST_Walls },
            { "Floors", BuiltInCategory.OST_Floors },
            { "Roofs", BuiltInCategory.OST_Roofs },
            { "Doors", BuiltInCategory.OST_Doors },
            { "Windows", BuiltInCategory.OST_Windows },
            { "Rooms", BuiltInCategory.OST_Rooms },
            { "Columns", BuiltInCategory.OST_Columns },
            { "StructuralColumns", BuiltInCategory.OST_StructuralColumns },
            { "Beams", BuiltInCategory.OST_StructuralFraming },
            { "StructuralFraming", BuiltInCategory.OST_StructuralFraming },
            { "Stairs", BuiltInCategory.OST_Stairs },
            { "Railings", BuiltInCategory.OST_StairsRailing },
            { "Ceilings", BuiltInCategory.OST_Ceilings },
            { "Furniture", BuiltInCategory.OST_Furniture },
            { "FurnitureSystems", BuiltInCategory.OST_FurnitureSystems },
            { "Casework", BuiltInCategory.OST_Casework },
            { "Plumbing", BuiltInCategory.OST_PlumbingFixtures },
            { "PlumbingFixtures", BuiltInCategory.OST_PlumbingFixtures },
            { "MechanicalEquipment", BuiltInCategory.OST_MechanicalEquipment },
            { "ElectricalFixtures", BuiltInCategory.OST_ElectricalFixtures },
            { "ElectricalEquipment", BuiltInCategory.OST_ElectricalEquipment },
            { "LightingFixtures", BuiltInCategory.OST_LightingFixtures },
            { "GenericModels", BuiltInCategory.OST_GenericModel },
            { "GenericModel", BuiltInCategory.OST_GenericModel },
            { "Areas", BuiltInCategory.OST_Areas },
            { "Spaces", BuiltInCategory.OST_MEPSpaces },
            { "MEPSpaces", BuiltInCategory.OST_MEPSpaces },
            { "CurtainPanels", BuiltInCategory.OST_CurtainWallPanels },
            { "Curtain Panels", BuiltInCategory.OST_CurtainWallPanels },
            { "CurtainWallPanels", BuiltInCategory.OST_CurtainWallPanels },
            { "Mullions", BuiltInCategory.OST_CurtainWallMullions },
            { "CurtainWallMullions", BuiltInCategory.OST_CurtainWallMullions },
            { "Grids", BuiltInCategory.OST_Grids },
            { "Levels", BuiltInCategory.OST_Levels },
            { "Views", BuiltInCategory.OST_Views },
            { "Sheets", BuiltInCategory.OST_Sheets },
            // Groups and section marks are no entries of doc.Settings.Categories.
            { "Detail Groups", BuiltInCategory.OST_IOSDetailGroups },
            { "Model Groups", BuiltInCategory.OST_IOSModelGroups },
            { "Pipes", BuiltInCategory.OST_PipeCurves },
            { "PipeCurves", BuiltInCategory.OST_PipeCurves },
            { "Ducts", BuiltInCategory.OST_DuctCurves },
            { "DuctCurves", BuiltInCategory.OST_DuctCurves },
            { "CableTray", BuiltInCategory.OST_CableTray },
            { "Conduit", BuiltInCategory.OST_Conduit },
            { "Parking", BuiltInCategory.OST_Parking },
            { "Topography", BuiltInCategory.OST_Topography },
            { "Site", BuiltInCategory.OST_Site },
            { "Ramps", BuiltInCategory.OST_Ramps },
            { "StructuralFoundation", BuiltInCategory.OST_StructuralFoundation },
            { "Foundations", BuiltInCategory.OST_StructuralFoundation },
        };

    /// <summary>
    /// Resolve a category name to a BuiltInCategory.
    /// Tries: OST_ enum → friendly English name.
    /// </summary>
    public static BuiltInCategory? Resolve(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        string bicName = name.StartsWith("OST_") ? name : "OST_" + name;
        if (Enum.TryParse<BuiltInCategory>(bicName, true, out var bic))
            return bic;

        if (FriendlyNameMap.TryGetValue(name, out var mapped))
            return mapped;

        return null;
    }

    /// <summary>
    /// Resolve a category name to an ElementId. Resolution is deterministic — exact match
    /// only, no substring fallback (substring matching on "Stair" would silently select
    /// categories like "Stair Support" or "Stair Tread Number", masking user typos).
    /// Tries, in order:
    ///   1. OST_ enum name → BuiltInCategory → category id
    ///   2. English friendly name (FriendlyNameMap) → BuiltInCategory → category id
    ///   3. Exact (case-insensitive) match against the localized display name
    /// Returns null when none of these match.
    /// </summary>
    public static ElementId? ResolveToId(Document doc, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var bic = Resolve(name);
        if (bic.HasValue)
        {
            var cat = doc.Settings.Categories.Cast<Category>()
                .FirstOrDefault(c => c.Id.Equals(new ElementId(bic.Value)));
            if (cat != null) return cat.Id;

            // The settings list only holds the categories of the visibility dialog. Detail groups,
            // section marks and others are categories all the same.
            cat = Category.GetCategory(doc, bic.Value);
            if (cat != null) return cat.Id;
        }

        var displayMatch = doc.Settings.Categories.Cast<Category>()
            .FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return displayMatch?.Id;
    }

    /// <summary>
    /// Resolves each name (OST_ name, English name or display name). Names that match nothing
    /// are returned in <paramref name="unknown"/>. <paramref name="anyBuiltIn"/> also takes built-in
    /// categories this document has no Category object for; good for filters only.
    /// </summary>
    public static List<ElementId> ResolveMany(Document doc, IEnumerable<string> names, out List<string> unknown,
        bool anyBuiltIn = false)
    {
        var ids = new List<ElementId>();
        unknown = new List<string>();
        foreach (var name in names)
        {
            var id = ResolveToId(doc, name);
            if (id == null && anyBuiltIn && Resolve(name) is BuiltInCategory bic && Category.IsBuiltInCategoryValid(bic))
                id = new ElementId(bic);
            if (id != null) { if (!ids.Contains(id)) ids.Add(id); }
            else unknown.Add(name);
        }
        return ids;
    }

    /// <summary>"'X' is not a category. Did you mean: A, B?" with up to five close names.</summary>
    public static string Unknown(Document doc, IEnumerable<string> names)
    {
        var parts = new List<string>();
        var all = doc.Settings.Categories.Cast<Category>().Select(c => c.Name).ToList();
        foreach (var name in names)
        {
            var key = name.Replace("OST_", "").Replace(" ", "").ToLowerInvariant();
            var stem = key.Length > 4 ? key.Substring(0, key.Length - 1) : key;
            var close = all.Where(n =>
                {
                    var k = n.Replace(" ", "").ToLowerInvariant();
                    return k.Contains(stem) || (k.Length > 3 && stem.Contains(k));
                })
                .OrderBy(n => n.Length).Take(5).ToList();
            parts.Add(close.Count > 0
                ? $"'{name}' is not a category (did you mean {string.Join(", ", close)}?)"
                : $"'{name}' is not a category");
        }
        return string.Join("; ", parts) + ". Use OST_ names or display names, e.g. OST_Walls or Walls.";
    }

    /// <summary>
    /// Check if an element's category matches the given name (language-independent).
    /// </summary>
    public static bool CategoryMatches(Document doc, Element element, string categoryName)
    {
        if (element?.Category == null || string.IsNullOrWhiteSpace(categoryName)) return false;
        var targetId = ResolveToId(doc, categoryName);
        if (targetId == null) return false;
        return element.Category.Id.Equals(targetId);
    }
}
