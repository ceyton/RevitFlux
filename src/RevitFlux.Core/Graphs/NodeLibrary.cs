using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Graphs;

/// <summary>One thing the canvas can add: a value node, or a Revit action with ready arguments.</summary>
public sealed class LibraryEntry
{
    public LibraryEntry(string category, string title, string detail, string glyph, string brush, Func<GraphNode> make,
        string? tool = null, string? keywords = null)
    {
        Category = category;
        Title = title;
        Detail = detail;
        Glyph = glyph;
        Brush = brush;
        Make = make;
        Tool = tool;
        Keywords = keywords ?? "";
    }

    public string Category { get; }
    public string Title { get; }
    public string Detail { get; }
    /// <summary>A Segoe Fluent Icons character.</summary>
    public string Glyph { get; }
    /// <summary>The theme brush that colors it (PortNumber, PortIds, Accent, ...).</summary>
    public string Brush { get; }
    public string? Tool { get; }
    public string Keywords { get; }
    /// <summary>A fresh node, ports filled in, not yet in a graph.</summary>
    public Func<GraphNode> Make { get; }

    private GraphNode? _sample;
    /// <summary>One node made once, to read its ports.</summary>
    public GraphNode Sample => _sample ??= Make();

    public override string ToString() => Title;
}

/// <summary>An entry that fits a dropped wire, and the port the wire goes to.</summary>
public sealed class LibrarySuggestion
{
    public LibrarySuggestion(LibraryEntry entry, string port, int score)
    {
        Entry = entry;
        Port = port;
        Score = score;
    }

    public LibraryEntry Entry { get; }
    public string Port { get; }
    public int Score { get; }
}

/// <summary>
/// The node library: value and list nodes, and the common Revit actions as tool nodes whose
/// arguments are already filled in (lengths in mm, levels by elevation or id 30 as in a
/// default template). Every input can be edited on the node or driven by a wire.
/// </summary>
public static class NodeLibrary
{
    public const string Inputs = "Inputs";
    public const string Pick = "Pick in Revit";
    public const string Lists = "Lists and math";
    public const string Find = "Find in Revit";
    public const string Create = "Create";
    public const string Modify = "Modify";
    public const string Annotate = "Views and annotation";
    public const string AllTools = "All Revit tools";

    /// <summary>Tools that only read the model and appear in the library (others come from the router).</summary>
    public static readonly HashSet<string> ReadTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "ai_element_filter", "filter_by_parameter_value", "get_selected_elements", "get_current_view_elements",
        "get_available_family_types", "get_elements_in_spatial_volume", "get_element_parameters", "measure_between_elements"
    };

    public static GraphNode Value(NodeKind kind, string? name = null)
    {
        var node = new GraphNode { Kind = kind, Name = name };
        switch (kind)
        {
            case NodeKind.Number:
                node.Value = 1000; node.Min = 0; node.Max = 5000; node.Step = 50;
                break;
            case NodeKind.Text:
                node.Text = "";
                break;
            case NodeKind.Expression:
                node.Text = "a * 2";
                break;
        }
        node.EnsurePorts();
        return node;
    }

    /// <summary>A tool node from arguments; its inputs come from them.</summary>
    public static GraphNode ToolNode(string tool, string argsJson, string? title = null, bool? reads = null)
    {
        var args = JObject.Parse(argsJson);
        return new GraphNode
        {
            Kind = NodeKind.Tool,
            Tool = tool,
            Title = title,
            Args = args,
            Inputs = ArgPaths.Inputs(args, out _),
            Reads = reads ?? ReadTools.Contains(tool)
        };
    }

    private static readonly List<LibraryEntry> Built = Build();

    /// <summary>The curated entries, in display order.</summary>
    public static IReadOnlyList<LibraryEntry> Entries => Built;

    private static List<LibraryEntry> Build()
    {
        var list = new List<LibraryEntry>();
        void V(string category, NodeKind kind, string title, string detail, string glyph, string brush, string? keywords = null, Action<GraphNode>? tweak = null) =>
            list.Add(new LibraryEntry(category, title, detail, glyph, brush, () =>
            {
                var n = Value(kind);
                tweak?.Invoke(n);
                n.EnsurePorts();
                return n;
            }, keywords: keywords));
        void T(string category, string title, string detail, string glyph, string tool, string args, string? keywords = null)
        {
            var reads = ReadTools.Contains(tool);
            list.Add(new LibraryEntry(category, title, detail, glyph, reads ? "PortIds" : category == Modify ? "WarningText" : "Accent",
                () => ToolNode(tool, args, title, reads), tool, keywords));
        }

        // Inputs
        V(Inputs, NodeKind.Number, "Number slider", "A number you drag: lengths, heights, angles", "", "PortNumber", "slider value length");
        V(Inputs, NodeKind.Number, "Count slider", "A whole number: how many", "", "PortNumber", "integer slider count", n => { n.Value = 3; n.Min = 1; n.Max = 20; n.Step = 1; });
        V(Inputs, NodeKind.Toggle, "Toggle", "On or off", "", "PortBool", "boolean switch true false");
        V(Inputs, NodeKind.Text, "Text", "A name, a type, a parameter value", "", "PortText", "string name");
        V(Inputs, NodeKind.Point, "Point", "x, y, z in mm; pick one in Revit", "", "PortPoint", "xyz coordinate location pick");

        // Pick in Revit
        V(Pick, NodeKind.Elements, "Pick elements", "Elements you pick or select in Revit", "", "PortIds", "select set elements selection revit");
        V(Pick, NodeKind.Point, "Pick a point", "A point you click in a Revit view", "", "PortPoint", "click location revit");

        // Lists and math
        V(Lists, NodeKind.Series, "Series", "start, start + step, ...: a list", "", "PortNumber", "list sequence repeat");
        V(Lists, NodeKind.Range, "Range", "count values from one number to another", "", "PortNumber", "list divide domain");
        V(Lists, NodeKind.Expression, "Formula", "Math on inputs: a * 2 + b", "", "PortNumber", "expression math calculate");
        V(Lists, NodeKind.Item, "List item", "Pick one item by index (-1 is the last)", "", "PortAny", "index first last get");
        V(Lists, NodeKind.Gate, "Gate (if)", "Passes a value only when a condition holds; else what follows does not run", "", "PortAny", "if condition when switch stop branch logic");
        V(Lists, NodeKind.Dispatch, "Dispatch", "Splits a list in two by a true/false pattern (from a formula like a > 3000)", "", "PortAny", "split filter cull condition partition where logic");
        V(Lists, NodeKind.Watch, "Watch", "Shows what flows through a wire", "", "PortAny", "panel show preview inspect debug");

        // Find in Revit (read only)
        T(Find, "Elements of category", "All walls, doors, ...: up to maxElements", "", "ai_element_filter",
            @"{""filterCategory"":""OST_Walls"",""maxElements"":500}", "collect filter category all");
        T(Find, "Elements by parameter", "Where a parameter equals, contains, ... a value", "", "filter_by_parameter_value",
            @"{""categories"":[""OST_Walls""],""parameterName"":""Comments"",""condition"":""equals"",""value"":""""}", "filter where value search");
        T(Find, "Selected in Revit", "What is selected in Revit when the graph runs", "", "get_selected_elements", "{}", "selection current");
        T(Find, "Elements in view", "Elements visible in the active view", "", "get_current_view_elements",
            @"{""modelCategoryList"":[""OST_Walls""],""limit"":500}", "visible active view");
        T(Find, "Elements in rooms", "Elements inside rooms", "", "get_elements_in_spatial_volume",
            @"{""volumeType"":""room"",""volumeIds"":[]}", "room space contained inside");
        T(Find, "Family types", "Loaded types of a category", "", "get_available_family_types",
            @"{""categoryList"":[""OST_Doors""]}", "type symbol family");
        T(Find, "Element parameters", "Every parameter of elements", "", "get_element_parameters",
            @"{""elementIds"":[]}", "read properties values");
        T(Find, "Measure", "Distance between two elements or points", "", "measure_between_elements",
            @"{""point1"":{""x"":0.0,""y"":0.0,""z"":0.0},""point2"":{""x"":1000.0,""y"":0.0,""z"":0.0}}", "distance length");

        // Create
        T(Create, "Wall", "A wall along a line", "", "create_line_based_element",
            @"{""data"":[{""category"":""OST_Walls"",""locationLine"":{""p0"":{""x"":0.0,""y"":0.0,""z"":0.0},""p1"":{""x"":5000.0,""y"":0.0,""z"":0.0}},""height"":3000.0,""baseLevel"":0.0,""baseOffset"":0.0}]}",
            "line create build");
        T(Create, "Beam", "A structural beam along a line", "", "create_line_based_element",
            @"{""data"":[{""category"":""OST_StructuralFraming"",""locationLine"":{""p0"":{""x"":0.0,""y"":0.0,""z"":3000.0},""p1"":{""x"":6000.0,""y"":0.0,""z"":3000.0}},""baseLevel"":0.0}]}",
            "framing structure line");
        T(Create, "Family instance", "A door, column, furniture... at a point", "", "create_point_based_element",
            @"{""data"":[{""category"":""OST_Furniture"",""locationPoint"":{""x"":0.0,""y"":0.0,""z"":0.0},""baseLevel"":0.0,""rotation"":0.0}]}",
            "place component column furniture door window");
        T(Create, "Instances of a type", "Many instances of one type, by name", "", "place_instances",
            @"{""type"":"""",""placements"":[{""at"":[0.0,0.0,0.0]}]}", "place family type array points");
        T(Create, "Floor", "A floor from an outline", "", "create_floor",
            @"{""boundaryPoints"":[{""x"":0.0,""y"":0.0},{""x"":5000.0,""y"":0.0},{""x"":5000.0,""y"":4000.0},{""x"":0.0,""y"":4000.0}],""levelElevation"":0.0}",
            "slab outline boundary");
        T(Create, "Level", "A level at an elevation", "", "create_level",
            @"{""name"":""Level"",""elevation"":3000.0,""createFloorPlan"":true}", "storey height elevation");
        T(Create, "Grid", "Grid lines in x and y", "", "create_grid",
            @"{""xCount"":3,""yCount"":3,""xSpacing"":6000.0,""ySpacing"":6000.0}", "axis column grid");
        T(Create, "Room", "A room at a point inside walls", "", "create_room",
            @"{""location"":{""x"":1000.0,""y"":1000.0},""levelId"":30,""name"":""Room""}", "space area name");
        T(Create, "Rooms from walls", "Rooms in every closed loop of walls on a level", "", "spatial_elements",
            @"{""action"":""rooms_from_walls"",""levelName"":""L1""}", "auto rooms");
        T(Create, "Pipe or duct run", "A run with elbows through points", "", "create_mep_curves",
            @"{""kind"":""pipe"",""points"":[[0.0,0.0,3000.0],[5000.0,0.0,3000.0]],""levelName"":""L1""}", "mep duct pipe conduit tray");
        T(Create, "Beam system", "Beams over a rectangle at a spacing", "", "create_structural_framing_system",
            @"{""levelName"":""L1"",""xMin"":0.0,""xMax"":6000.0,""yMin"":0.0,""yMax"":6000.0,""spacing"":1000.0}", "joists framing");
        T(Create, "View", "A floor plan, 3D, section or drafting view", "", "create_view",
            @"{""viewType"":""floorplan"",""levelId"":30,""name"":""New plan""}", "plan 3d section");
        T(Create, "Sheet", "A sheet with a number and a name", "", "create_sheet",
            @"{""sheetNumber"":""A101"",""sheetName"":""Plan""}", "drawing titleblock");
        T(Create, "Place view on sheet", "A view as a viewport on a sheet", "", "place_viewport",
            @"{""sheetId"":0,""viewId"":0,""positionX"":0.0,""positionY"":0.0}", "viewport sheet");

        // Modify
        T(Modify, "Move", "Move elements by a vector", "", "modify_element",
            @"{""elementIds"":[],""action"":""move"",""translation"":{""x"":1000.0,""y"":0.0,""z"":0.0}}", "translate shift");
        T(Modify, "Rotate", "Rotate elements around a point", "", "modify_element",
            @"{""elementIds"":[],""action"":""rotate"",""rotationCenter"":{""x"":0.0,""y"":0.0,""z"":0.0},""rotationAngle"":90.0}", "turn angle");
        T(Modify, "Mirror", "Mirror elements across a plane", "", "modify_element",
            @"{""elementIds"":[],""action"":""mirror"",""mirrorPlaneOrigin"":{""x"":0.0,""y"":0.0,""z"":0.0},""mirrorPlaneNormal"":{""x"":1.0,""y"":0.0,""z"":0.0}}", "flip reflect");
        T(Modify, "Copy", "Copy elements by an offset", "", "copy_elements",
            @"{""elementIds"":[],""offsetX"":1000.0,""offsetY"":0.0,""offsetZ"":0.0}", "duplicate offset");
        T(Modify, "Array", "Copies in a row", "", "create_array",
            @"{""elementIds"":[],""arrayType"":""linear"",""count"":3,""spacingX"":1000.0,""spacingY"":0.0,""associative"":false}", "repeat linear radial");
        T(Modify, "Set parameter", "Set one parameter on elements", "", "set_element_parameters",
            @"{""requests"":[{""elementId"":0,""parameterName"":""Comments"",""value"":""""}]}", "value comments mark write");
        T(Modify, "Change type", "Give elements another type", "", "change_element_type",
            @"{""elementIds"":[],""targetTypeName"":""""}", "swap type family");
        T(Modify, "Delete", "Delete elements (asks first)", "", "delete_element",
            @"{""elementIds"":[]}", "remove erase");

        // Views and annotation
        T(Annotate, "Tag", "Tag elements in the active view", "", "tag_elements",
            @"{""elementIds"":[],""leader"":false}", "label annotate");
        T(Annotate, "Dimension", "A dimension between elements", "", "create_dimensions",
            @"{""dimensions"":[{""elementIds"":[]}]}", "measure annotate");
        T(Annotate, "Text note", "Text at a point in the active view", "", "create_text_note",
            @"{""textNotes"":[{""text"":""Note"",""position"":{""x"":0.0,""y"":0.0,""z"":0.0}}]}", "label annotate");
        T(Annotate, "Color by parameter", "Color a category by a parameter's values", "", "color_elements",
            @"{""categoryName"":""OST_Walls"",""parameterName"":""Type Name""}", "colour scheme graphics");
        T(Annotate, "Override color", "Color elements in the active view", "", "override_graphics",
            @"{""elementIds"":[],""overrides"":{""color"":[255,0,0]}}", "graphics colour highlight");
        T(Annotate, "Hide in view", "Hide elements in the active view", "", "operate_element",
            @"{""action"":""hide"",""elementIds"":[]}", "visibility");
        T(Annotate, "Isolate in view", "Show only these elements for now", "", "operate_element",
            @"{""action"":""isolate"",""elementIds"":[]}", "temporary visibility");
        T(Annotate, "Select in Revit", "Select elements in Revit", "", "operate_element",
            @"{""action"":""select"",""elementIds"":[]}", "selection highlight");
        return list;
    }

    /// <summary>Any tool by name, with empty arguments (edit them on the node).</summary>
    public static LibraryEntry Raw(string tool, bool reads)
    {
        reads = reads && Tools.EffectCatalog.OnlyReads(tool);
        return new LibraryEntry(AllTools, GraphNode.Friendly(tool), tool, reads ? "" : "", reads ? "PortIds" : "Accent",
            () => new GraphNode { Kind = NodeKind.Tool, Tool = tool, Args = new JObject(), Reads = reads }, tool);
    }

    /// <summary>
    /// Entries that can take a wire of <paramref name="type"/>: from an output (the entry needs a
    /// fitting input) or into an input (the entry needs a fitting output). Best fit first.
    /// </summary>
    public static List<LibrarySuggestion> Suggest(IEnumerable<LibraryEntry> entries, PortType type, bool fromOutput, Func<LibraryEntry, int>? used = null)
    {
        var result = new List<LibrarySuggestion>();
        var order = 0;
        foreach (var entry in entries)
        {
            order++;
            GraphNode node;
            try { node = entry.Sample; }
            catch (Exception ex) when (ex is FormatException or ArgumentException or Newtonsoft.Json.JsonException) { continue; }
            string? port = null;
            var best = int.MaxValue;
            if (fromOutput)
            {
                foreach (var input in node.Inputs)
                {
                    if (!GraphNode.Fits(type, input.Type)) continue;
                    var s = Fit(type, input.Type);
                    if (s < best) { best = s; port = input.Name; }
                }
            }
            else
            {
                foreach (var output in node.OutputNames())
                {
                    var t = node.Kind == NodeKind.Tool && output == "result" ? PortType.Any : GraphNode.OutputType(node.Kind, output);
                    if (!GraphNode.Fits(t, type)) continue;
                    var s = Fit(t, type);
                    if (s < best) { best = s; port = output; }
                }
            }
            // Same fit: what this person adds most, then actions on elements before lookups, then library order.
            var often = 99 - Math.Min(99, used?.Invoke(entry) ?? 0);
            if (port != null) result.Add(new LibrarySuggestion(entry, port, best * 100000 + often * 1000 + Weight(entry.Category) * 100 + Math.Min(order, 99)));
        }
        return result.OrderBy(r => r.Score).ToList();
    }

    private static int Weight(string category) => category switch
    {
        Modify => 0,
        Annotate => 1,
        Create => 2,
        Inputs or Pick => 3,
        Find => 4,
        Lists => 5,
        _ => 6
    };

    /// <summary>The glyph of the library entry a tool node came from (by title, else by tool).</summary>
    public static string? GlyphFor(GraphNode node)
    {
        if (node.Kind != NodeKind.Tool || node.Tool == null) return null;
        return (Built.FirstOrDefault(e => e.Tool == node.Tool && e.Title == node.Title)
                ?? Built.FirstOrDefault(e => e.Tool == node.Tool))?.Glyph;
    }

    /// <summary>
    /// How well an entry matches search words: -1 when a word is missing, else lower is better
    /// (a title that starts with the word beats one that only mentions it in its detail).
    /// </summary>
    public static int Score(LibraryEntry entry, string[] words)
    {
        var title = entry.Title.ToLowerInvariant();
        var rest = (entry.Category + " " + entry.Detail + " " + entry.Keywords + " " + entry.Tool).ToLowerInvariant();
        var score = 0;
        foreach (var w in words)
        {
            if (title.StartsWith(w, StringComparison.Ordinal)) score += 0;
            else if (title.Contains(" " + w)) score += 1;
            else if (title.Contains(w)) score += 2;
            else if (rest.Contains(w)) score += 4;
            else return -1;
        }
        return score;
    }

    /// <summary>Library entries for search words, best first (all when no words).</summary>
    public static List<LibraryEntry> Search(IEnumerable<LibraryEntry> entries, string? query, int max = 30)
    {
        var words = (query ?? "").ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var list = entries.ToList();
        if (words.Length == 0) return list.Take(max).ToList();
        return list.Select((e, i) => (e, s: Score(e, words), i)).Where(p => p.s >= 0)
            .OrderBy(p => p.s).ThenBy(p => p.i).Take(max).Select(p => p.e).ToList();
    }

    /// <summary>An entry for the assistant: its title, tool and typed ports (inputs name:type).</summary>
    public static JObject Describe(LibraryEntry entry)
    {
        var o = new JObject { ["entry"] = entry.Title };
        if (entry.Tool != null) o["tool"] = entry.Tool;
        GraphNode node;
        try { node = entry.Sample; }
        catch (Exception ex) when (ex is FormatException or ArgumentException or Newtonsoft.Json.JsonException) { return o; }
        if (node.Kind != NodeKind.Tool) o["kind"] = node.Kind.ToString().ToLowerInvariant();
        if (node.Inputs.Count > 0)
            o["in"] = new JArray(node.Inputs.Select(i => i.Name + ":" + i.Type.ToString().ToLowerInvariant()));
        o["out"] = new JArray(node.OutputNames().Select(p =>
            p + ":" + (node.Kind == NodeKind.Tool && p == "result" ? "any" : GraphNode.OutputType(node.Kind, p).ToString().ToLowerInvariant())));
        return o;
    }

    /// <summary>0: same type; 1: close (numbers into ids, ids into one id); 3: a catch-all Any.</summary>
    private static int Fit(PortType from, PortType to)
    {
        if (from == to) return 0;
        if (from == PortType.Any || to == PortType.Any) return 3;
        return 1;
    }
}
