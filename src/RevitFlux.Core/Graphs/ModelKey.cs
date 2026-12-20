using System;

namespace RevitFlux.Core.Graphs;

/// <summary>
/// The identity key of a model as graphs, picks and recorded calls store it: central:..., path:...
/// or, for a model never saved, unsaved:Title#token. The token belongs to one open document, so
/// two unsaved "Project1" are never the same model.
/// </summary>
public static class ModelKey
{
    private const string UnsavedPrefix = "unsaved:";

    public static string Unsaved(string title, string? token) =>
        UnsavedPrefix + title + (string.IsNullOrEmpty(token) ? "" : "#" + token);

    public static bool IsUnsaved(string key) => key.StartsWith(UnsavedPrefix, StringComparison.Ordinal);

    /// <summary>True when a key stored before the first save belongs to the document that now has this token.</summary>
    public static bool IsBeforeSave(string? stored, string? token) =>
        stored != null && !string.IsNullOrEmpty(token) && IsUnsaved(stored) && stored.EndsWith("#" + token, StringComparison.Ordinal);

    /// <summary>The key without the token, for people.</summary>
    public static string Readable(string key)
    {
        if (!IsUnsaved(key)) return key;
        var cut = key.LastIndexOf("#doc-", StringComparison.Ordinal);
        return cut < 0 ? key : key.Substring(0, cut);
    }
}
