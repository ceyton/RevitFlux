using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Graphs;

namespace RevitFlux.Core.Widgets;

/// <summary>A widget file or manifest that is refused, with the reason for the user.</summary>
public sealed class WidgetException : Exception
{
    public WidgetException(string message) : base(message) { }
}

/// <summary>One question on a widget's face. It feeds the node with this stable uid.</summary>
public sealed class WidgetInput
{
    public static readonly string[] Types = { "number", "toggle", "text", "choice", "elements", "point" };

    [JsonProperty("node")] public string Node { get; set; } = "";
    [JsonProperty("label")] public string Label { get; set; } = "";
    [JsonProperty("type")] public string Type { get; set; } = "";
    /// <summary>elements: only this category, e.g. OST_Doors.</summary>
    [JsonProperty("category", NullValueHandling = NullValueHandling.Ignore)] public string? Category { get; set; }
    /// <summary>number: shown next to the box; the value itself is not converted.</summary>
    [JsonProperty("unit", NullValueHandling = NullValueHandling.Ignore)] public string? Unit { get; set; }
    [JsonProperty("min", NullValueHandling = NullValueHandling.Ignore)] public double? Min { get; set; }
    [JsonProperty("max", NullValueHandling = NullValueHandling.Ignore)] public double? Max { get; set; }
    /// <summary>choice: the texts to choose from.</summary>
    [JsonProperty("options", NullValueHandling = NullValueHandling.Ignore)] public List<string>? Options { get; set; }

    /// <summary>The node kind an input type sets.</summary>
    public static NodeKind? KindFor(string type) => type switch
    {
        "number" => NodeKind.Number,
        "toggle" => NodeKind.Toggle,
        "text" or "choice" => NodeKind.Text,
        "elements" => NodeKind.Elements,
        "point" => NodeKind.Point,
        _ => null
    };
}

public sealed class WidgetRef
{
    [JsonProperty("id")] public string Id { get; set; } = "";
    [JsonProperty("version")] public string Version { get; set; } = "";
}

public sealed class WidgetRequires
{
    [JsonProperty("revitFlux", NullValueHandling = NullValueHandling.Ignore)] public string? RevitFlux { get; set; }
    /// <summary>Revit years it runs in; left out = any.</summary>
    [JsonProperty("revit", NullValueHandling = NullValueHandling.Ignore)] public List<int>? Revit { get; set; }
}

/// <summary>
/// What a widget says about itself. It never says what the widget may do: that is computed from
/// its graph (<see cref="WidgetCheck"/>), so a field that claims permissions is refused.
/// </summary>
public sealed class WidgetManifest
{
    public const int CurrentFormat = 1;
    public const int MaxInputs = 20;

    [JsonProperty("format")] public int Format { get; set; } = CurrentFormat;
    [JsonProperty("kind")] public string Kind { get; set; } = "tool";
    [JsonProperty("id")] public string Id { get; set; } = "";
    [JsonProperty("version")] public string Version { get; set; } = "1.0.0";
    [JsonProperty("name")] public string Name { get; set; } = "";
    [JsonProperty("summary", NullValueHandling = NullValueHandling.Ignore)] public string? Summary { get; set; }
    [JsonProperty("license")] public string License { get; set; } = "MIT";
    [JsonProperty("remixOf", NullValueHandling = NullValueHandling.Ignore)] public WidgetRef? RemixOf { get; set; }
    [JsonProperty("requires", NullValueHandling = NullValueHandling.Ignore)] public WidgetRequires? Requires { get; set; }
    [JsonProperty("inputs")] public List<WidgetInput> Inputs { get; set; } = new List<WidgetInput>();

    private static readonly Regex IdShape = new Regex(@"\Aw-[0-9a-f]{12}\z", RegexOptions.CultureInvariant);
    private static readonly Regex VersionShape = new Regex(@"\A(0|[1-9][0-9]{0,3})\.(0|[1-9][0-9]{0,3})\.(0|[1-9][0-9]{0,3})\z", RegexOptions.CultureInvariant);

    public static bool IsId(string? id) => id != null && IdShape.IsMatch(id);
    public static bool IsVersion(string? version) => version != null && VersionShape.IsMatch(version);
    public static int Compare(string a, string b) => System.Version.Parse(a).CompareTo(System.Version.Parse(b));

    /// <summary>What is wrong with the manifest on its own (see <see cref="WidgetCheck"/> for the graph).</summary>
    public List<string> Problems()
    {
        var p = new List<string>();
        if (Format != CurrentFormat) p.Add($"format {Format} is not supported (this RevitFlux reads {CurrentFormat})");
        if (Kind != "tool") p.Add($"kind '{WidgetText.Short(Kind)}' is not supported");
        if (!IsId(Id)) p.Add("id must look like w-4f1c0a9be2d7");
        if (!IsVersion(Version)) p.Add("version must look like 1.2.0");
        Line(p, "name", Name, 80);
        if (Summary != null) Line(p, "summary", Summary, 300);
        Line(p, "license", License, 40);
        if (RemixOf != null && (!IsId(RemixOf.Id) || !IsVersion(RemixOf.Version))) p.Add("remixOf needs a widget id and version");
        if (Requires?.RevitFlux is { } flux && !IsVersion(flux)) p.Add("requires.revitFlux must look like 0.4.0");
        if (Requires?.Revit is { } years && (years.Count == 0 || years.Count > 20 || years.Any(y => y < 2020 || y > 2100))) p.Add("requires.revit must list Revit years");
        if (Inputs.Count > MaxInputs) p.Add($"at most {MaxInputs} inputs ({Inputs.Count})");
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nodes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in Inputs)
        {
            if (input == null) { p.Add("an input is empty"); continue; }
            Line(p, "input label", input.Label, 60);
            var name = $"input '{WidgetText.Short(input.Label)}'";
            if (!labels.Add(input.Label ?? "")) p.Add($"{name}: two inputs share this label");
            if (!nodes.Add(input.Node ?? "")) p.Add($"{name}: two inputs feed the same node");
            if (!WidgetInput.Types.Contains(input.Type)) { p.Add($"{name}: type is {string.Join(", ", WidgetInput.Types)}"); continue; }
            if (input.Unit != null) Line(p, "unit", input.Unit, 12);
            if (input.Type != "number" && (input.Unit != null || input.Min != null || input.Max != null)) p.Add($"{name}: unit, min and max are for numbers");
            if (!Finite(input.Min) || !Finite(input.Max) || input.Min > input.Max) p.Add($"{name}: min must be below max");
            if (input.Category != null && (input.Type != "elements" || !Regex.IsMatch(input.Category, @"\AOST_[A-Za-z0-9_]{1,80}\z")))
                p.Add($"{name}: category is for elements, e.g. OST_Doors");
            if ((input.Type == "choice") != (input.Options != null)) p.Add($"{name}: a choice, and only a choice, has options");
            if (input.Options != null)
            {
                if (input.Options.Count is 0 or > 50 || input.Options.Distinct().Count() != input.Options.Count) p.Add($"{name}: 1 to 50 different options");
                foreach (var o in input.Options) Line(p, "option", o, 200);
            }
        }
        return p;
    }

    /// <summary>Why it cannot run in this RevitFlux and Revit, or null.</summary>
    public string? Unsupported(string revitFlux, int? revitYear)
    {
        if (Requires?.RevitFlux is { } needed && Compare(needed, revitFlux) > 0) return $"needs RevitFlux {needed} or newer (this is {revitFlux})";
        if (Requires?.Revit is { } years && revitYear is { } year && !years.Contains(year)) return $"is made for Revit {string.Join(", ", years)} (this is {year})";
        return null;
    }

    private static bool Finite(double? d) => d == null || !(double.IsNaN(d.Value) || double.IsInfinity(d.Value));

    private static void Line(List<string> problems, string what, string? text, int max)
    {
        if (WidgetText.LineProblem(text, max) is { } why) problems.Add($"{what} {why}");
    }
}

/// <summary>Text written by strangers: one line, limited, and without characters that hide or
/// reorder what the reader sees.</summary>
public static class WidgetText
{
    public static string? LineProblem(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return "is empty";
        if (text!.Length > max) return $"is longer than {max} characters";
        return text.Any(Hidden) ? "holds line breaks or hidden characters" : null;
    }

    private static bool Hidden(char c) => CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format
        or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse;

    /// <summary>Any text, safe to put in a message.</summary>
    public static string Short(string? text, int max = 60)
    {
        var clean = new string((text ?? "").Select(c => Hidden(c) ? ' ' : c).ToArray());
        return clean.Length <= max ? clean : clean.Substring(0, max - 1) + "…";
    }
}

/// <summary>
/// Strict JSON: unknown fields, fields given twice, deep nesting and anything after the document
/// are refused, and so is a file that does not say exactly what was understood from it. What is
/// checked is then all there is.
/// </summary>
internal static class WidgetJson
{
    public const int MaxDepth = 32;

    private static readonly JsonSerializerSettings Strict = new JsonSerializerSettings
    {
        MissingMemberHandling = MissingMemberHandling.Error,
        DateParseHandling = DateParseHandling.None,
        MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
        TypeNameHandling = TypeNameHandling.None,
        MaxDepth = MaxDepth
    };

    public static T Read<T>(string text, string name, Func<JObject, T, JToken> understood) where T : class
    {
        try
        {
            JObject raw;
            using (var reader = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None, MaxDepth = MaxDepth })
            {
                if (!reader.Read() || reader.TokenType != JsonToken.StartObject) throw new WidgetException($"{name} must be one JSON object");
                raw = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error, CommentHandling = CommentHandling.Load });
                if (reader.Read()) throw new WidgetException($"{name} holds more than one document");
            }
            if (raw.DescendantsAndSelf().Any(t => t.Type == JTokenType.Comment)) throw new WidgetException($"{name} holds comments");
            var value = raw.ToObject<T>(JsonSerializer.Create(Strict)) ?? throw new WidgetException($"{name} is empty");
            if (!ArgsDigest.Same(raw, understood(raw, value)))
                throw new WidgetException($"{name} is not clean: it holds private, unused or wrong values. Export the widget again from RevitFlux.");
            return value;
        }
        catch (JsonException ex) { throw new WidgetException($"{name}: {WidgetText.Short(ex.Message, 200)}"); }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException or InvalidCastException or InvalidOperationException or NullReferenceException)
        {
            throw new WidgetException($"{name} cannot be read: {WidgetText.Short(ex.Message, 200)}");
        }
    }
}
