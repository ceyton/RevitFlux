using System.Text.Json;
using System.ComponentModel;
using System.Linq;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using RevitFlux.Server.Connection;

namespace RevitFlux.Server.Tools;

[McpServerToolType]
public static class ProjectTools
{
    [McpServerTool(Name = "get_warnings"), Description("Get model warnings from the active Revit document.")]
    public static async Task<string> GetWarnings(
        RevitConnectionManager revit,
        [Description("Maximum number of warnings to return")] int maxWarnings = 50,
        CancellationToken ct = default)
    {
        var p = new JObject { ["maxWarnings"] = maxWarnings };
        var result = await revit.ExecuteAsync("get_warnings", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "get_phases"), Description("List all project phases in the active Revit document.")]
    public static async Task<string> GetPhases(
        RevitConnectionManager revit,
        CancellationToken ct = default)
    {
        var result = await revit.ExecuteAsync("get_phases", new JObject(), ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "get_worksets"), Description("List all worksets in the active Revit document.")]
    public static async Task<string> GetWorksets(
        RevitConnectionManager revit,
        CancellationToken ct = default)
    {
        var result = await revit.ExecuteAsync("get_worksets", new JObject(), ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "manage_worksets"), Description("Create, rename, delete, or set the active workset (workshared models only). To LIST worksets use get_worksets.")]
    public static async Task<string> ManageWorksets(
        RevitConnectionManager revit,
        [Description("Action: create | rename | delete | set_active")] string action,
        [Description("Workset name (for create; also resolves the target for rename/delete/set_active if worksetId is omitted)")] string? name = null,
        [Description("Workset id (int) identifying the target for rename/delete/set_active")] int? worksetId = null,
        [Description("New name (for rename)")] string? newName = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (name != null) p["name"] = name;
        if (worksetId != null) p["worksetId"] = worksetId;
        if (newName != null) p["newName"] = newName;
        var result = await revit.ExecuteAsync("manage_worksets", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "load_family"), Description("Load or reload a .rfa family (no dialogs), or list loaded families.")]
    public static async Task<string> LoadFamily(
        RevitConnectionManager revit,
        [Description("list | load")] string action = "list",
        [Description("Path to the .rfa file")] string? familyPath = null,
        [Description("Filter by category (list)")] string? categoryFilter = null,
        [Description("Reload when a family with that name is already loaded")] bool? overwrite = null,
        [Description("On reload, also reset type parameter values from the file")] bool? overwriteParameterValues = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (familyPath != null) p["familyPath"] = familyPath;
        if (categoryFilter != null) p["categoryFilter"] = categoryFilter;
        if (overwrite != null) p["overwrite"] = overwrite;
        if (overwriteParameterValues != null) p["overwriteParameterValues"] = overwriteParameterValues;
        var result = await revit.ExecuteAsync("load_family", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "get_available_family_types"), Description("List family types. Filter by category or name; totalCount and truncated tell whether the list is complete.")]
    public static async Task<string> GetAvailableFamilyTypes(
        RevitConnectionManager revit,
        [Description("Filter by category names (OST codes, English, or localized labels)")] string[]? categoryList = null,
        [Description("Case-insensitive substring filter on family or type name")] string? familyNameFilter = null,
        [Description("Max types to return. Default: 500")] int? limit = null,
        [Description("Return a compact payload without uniqueId-heavy rows. Default: true")] bool compact = true,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (categoryList != null) p["categoryList"] = new JArray(categoryList);
        if (familyNameFilter != null) p["familyNameFilter"] = familyNameFilter;
        if (limit != null) p["limit"] = limit;
        var result = await revit.ExecuteAsync("get_available_family_types", p, ct);
        return ToolResponseShaper.Shape("get_available_family_types", result, compact, summaryOnly: false).ToLean();
    }

    [McpServerTool(Name = "analyze_model_statistics"), Description("Analyze element counts by category in the active Revit document.")]
    public static async Task<string> AnalyzeModelStatistics(
        RevitConnectionManager revit,
        [Description("Return compact summary")] bool compact = true,
        CancellationToken ct = default)
    {
        var p = new JObject { ["compact"] = compact };
        var result = await revit.ExecuteAsync("analyze_model_statistics", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "check_model_health"), Description("Run a model health check and return a health score.")]
    public static async Task<string> CheckModelHealth(
        RevitConnectionManager revit,
        CancellationToken ct = default)
    {
        var result = await revit.ExecuteAsync("check_model_health", new JObject(), ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "audit_families"), Description("Audit families in the Revit project. Lists loadable (.rfa) families by default; set includeSystemFamilies=true to also list system-family types (wall/floor/roof/ceiling types, including Foundation Slab).")]
    public static async Task<string> AuditFamilies(
        RevitConnectionManager revit,
        [Description("Filter by category (OST_* code, English friendly name, or localized display name)")] string? categoryFilter = null,
        [Description("Include unused families in the audit")] bool includeUnused = false,
        [Description("Also enumerate system-family types (WallType/FloorType/RoofType/CeilingType). Default: false")] bool? includeSystemFamilies = null,
        [Description("Sort order: instance_count | name. Default: instance_count")] string? sortBy = null,
        [Description("Return compact family rows without audit booleans (isInPlace/isEditable/isUnused/kind). Default: true")] bool compact = true,
        CancellationToken ct = default)
    {
        var p = new JObject { ["includeUnused"] = includeUnused };
        if (categoryFilter != null) p["categoryFilter"] = categoryFilter;
        if (includeSystemFamilies != null) p["includeSystemFamilies"] = includeSystemFamilies;
        if (sortBy != null) p["sortBy"] = sortBy;
        var result = await revit.ExecuteAsync("audit_families", p, ct);
        return ToolResponseShaper.Shape("audit_families", result, compact, summaryOnly: false).ToLean();
    }

    [McpServerTool(Name = "manage_phase_filters"), Description("List, set, or create Revit Phase Filters. Actions: list | set | create. The 'set' action changes one presentation (New | Demolished | Existing | Temporary) on one filter and preserves the other three. Presentations: None | ByCategory | Overridden | NotDisplayed.")]
    public static async Task<string> ManagePhaseFilters(
        RevitConnectionManager revit,
        [Description("Action: list | set | create. Default: list")] string? action = null,
        [Description("Filter name (for set/create)")] string? filterName = null,
        [Description("Filter element ID (alternative to filterName for set)")] long? filterId = null,
        [Description("Phase status to modify (for set): New | Demolished | Existing | Temporary")] string? status = null,
        [Description("Presentation value (for set): None | ByCategory | Overridden | NotDisplayed")] string? presentation = null,
        [Description("Name of the new filter (for create)")] string? name = null,
        [Description("New-phase presentation (for create). Default: ByCategory")] string? newStatus = null,
        [Description("Existing-phase presentation (for create). Default: ByCategory")] string? existingStatus = null,
        [Description("Demolished-phase presentation (for create). Default: ByCategory")] string? demolishedStatus = null,
        [Description("Temporary-phase presentation (for create). Default: ByCategory")] string? temporaryStatus = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (action != null) p["action"] = action;
        if (filterName != null) p["filterName"] = filterName;
        if (filterId != null) p["filterId"] = filterId;
        if (status != null) p["status"] = status;
        if (presentation != null) p["presentation"] = presentation;
        if (name != null) p["name"] = name;
        if (newStatus != null) p["newStatus"] = newStatus;
        if (existingStatus != null) p["existingStatus"] = existingStatus;
        if (demolishedStatus != null) p["demolishedStatus"] = demolishedStatus;
        if (temporaryStatus != null) p["temporaryStatus"] = temporaryStatus;
        var result = await revit.ExecuteAsync("manage_phase_filters", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "purge_unused"), Description("Purge unused families/types and materials, and optionally unreferenced view templates and view filters, from the project.")]
    public static async Task<string> PurgeUnused(
        RevitConnectionManager revit,
        [Description("Preview changes without applying")] bool dryRun = true,
        [Description("Also purge view templates not referenced by any view. Default: true")] bool? includeViewTemplates = null,
        [Description("Also purge view filters not applied to any view. Default: true")] bool? includeFilters = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["dryRun"] = dryRun };
        if (includeViewTemplates != null) p["includeViewTemplates"] = includeViewTemplates;
        if (includeFilters != null) p["includeFilters"] = includeFilters;
        var result = await revit.ExecuteAsync("purge_unused", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "clash_detection"), Description("Detect clashes between two element categories. Uses true solid-geometry intersection by default (fewer false positives than bounding boxes).")]
    public static async Task<string> ClashDetection(
        RevitConnectionManager revit,
        [Description("First category for clash detection (e.g. OST_Walls)")] string categoryA,
        [Description("Second category for clash detection (e.g. OST_Floors)")] string categoryB,
        [Description("Maximum number of clash pairs to return. Default: 100. Use higher values on dense models to discover the true clash count; lower for quick checks.")] int maxResults = 100,
        [Description("Bounding-box pre-filter tolerance in millimeters. Default: 0 (any overlap). Positive values shrink the test, ignoring tiny grazing intersections.")] double tolerance = 0,
        [Description("Confirm bbox candidates with true solid intersection. Default: true. Set false for a faster bbox-only approximation.")] bool? useSolidGeometry = null,
        CancellationToken ct = default)
    {
        var p = new JObject
        {
            ["categoryA"] = categoryA,
            ["categoryB"] = categoryB,
            ["maxResults"] = maxResults,
            ["tolerance"] = tolerance,
        };
        if (useSolidGeometry != null) p["useSolidGeometry"] = useSolidGeometry;
        var result = await revit.ExecuteAsync("clash_detection", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "create_level"), Description("Create, edit, rename, or delete a level. action=create|set|rename|delete. For set/rename/delete identify the level by levelId or name.")]
    public static async Task<string> CreateLevel(
        RevitConnectionManager revit,
        [Description("Level name (required for create; identifies the target for set/rename/delete when levelId is omitted)")] string? name = null,
        [Description("Elevation in mm (create, or set to change an existing level's elevation)")] double? elevation = null,
        [Description("Action: create | set | rename | delete. Default: create")] string? action = null,
        [Description("Level element id (identifies the target for set/rename/delete)")] long? levelId = null,
        [Description("Mark as a building story (create/set)")] bool? isBuildingStory = null,
        [Description("New name (for rename)")] string? newName = null,
        [Description("Preview changes without applying. Default: true")] bool? dryRun = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (action != null) p["action"] = action;
        if (name != null) p["name"] = name;
        if (elevation != null) p["elevation"] = elevation;
        if (levelId != null) p["levelId"] = levelId;
        if (isBuildingStory != null) p["isBuildingStory"] = isBuildingStory;
        if (newName != null) p["newName"] = newName;
        if (dryRun != null) p["dryRun"] = dryRun;
        var result = await revit.ExecuteAsync("create_level", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "create_room"), Description("Create a new room in the Revit project.")]
    public static async Task<string> CreateRoom(
        RevitConnectionManager revit,
        [Description("Level element ID where the room will be placed")] long levelId,
        [Description("X coordinate for room placement, in mm")] double x,
        [Description("Y coordinate for room placement, in mm")] double y,
        [Description("Room name")] string? name = null,
        CancellationToken ct = default)
    {
        var p = new JObject
        {
            ["levelId"] = levelId,
            ["location"] = new JObject { ["x"] = x, ["y"] = y, ["z"] = 0 },
        };
        if (name != null) p["name"] = name;
        var result = await revit.ExecuteAsync("create_room", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "delete_element"), Description("Delete elements from the Revit project.")]
    public static async Task<string> DeleteElement(
        RevitConnectionManager revit,
        [Description("Array of element IDs to delete")] long[] elementIds,
        [Description("Preview changes without applying")] bool dryRun = true,
        CancellationToken ct = default)
    {
        var p = new JObject
        {
            ["elementIds"] = new JArray(elementIds.Select(id => (object)id).ToArray()),
            ["dryRun"] = dryRun,
        };
        var result = await revit.ExecuteAsync("delete_element", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "duplicate_system_type"), Description("Duplicate, rename, or delete a system type (wall, floor, roof, ceiling). action=duplicate|rename|delete.")]
    public static async Task<string> DuplicateSystemType(
        RevitConnectionManager revit,
        [Description("Element ID of the source/target type")] long? sourceTypeId = null,
        [Description("Name for the new type (duplicate) or new name (rename)")] string? newName = null,
        [Description("Action: duplicate | rename | delete. Default: duplicate")] string? action = null,
        [Description("Source/target type name (alternative to sourceTypeId)")] string? sourceTypeName = null,
        [Description("Category to disambiguate the type name (e.g. Walls)")] string? category = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (action != null) p["action"] = action;
        if (sourceTypeId != null) p["sourceTypeId"] = sourceTypeId;
        if (newName != null) p["newName"] = newName;
        if (sourceTypeName != null) p["sourceTypeName"] = sourceTypeName;
        if (category != null) p["category"] = category;
        var result = await revit.ExecuteAsync("duplicate_system_type", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "batch_rename"), Description("Batch rename elements or system types in the Revit project. Supports both loadable-family elements and system types (wall/floor/ceiling/roof types).")]
    public static async Task<string> BatchRename(
        RevitConnectionManager revit,
        [Description("Array of element IDs to rename. Use this when you already have specific IDs.")] long[]? elementIds = null,
        [Description("Target category to rename. Valid values: views | sheets | levels | grids | rooms | walltypes | floortypes | ceilingtypes | rooftypes. Use 'floortypes' to rename system floor types.")] string? targetCategory = null,
        [Description("Text to find")] string? findText = null,
        [Description("Replacement text")] string? replaceText = null,
        [Description("Prefix to add")] string? prefix = null,
        [Description("Suffix to add")] string? suffix = null,
        [Description("Preview changes without applying")] bool dryRun = true,
        CancellationToken ct = default)
    {
        var p = new JObject { ["dryRun"] = dryRun };
        if (elementIds != null) p["elementIds"] = new JArray(elementIds.Select(id => (object)id).ToArray());
        if (targetCategory != null) p["targetCategory"] = targetCategory;
        if (findText != null) p["findText"] = findText;
        if (replaceText != null) p["replaceText"] = replaceText;
        if (prefix != null) p["prefix"] = prefix;
        if (suffix != null) p["suffix"] = suffix;
        var result = await revit.ExecuteAsync("batch_rename", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "rename_families"), Description("Rename loaded families (and optionally their types) with find/replace, prefix, or suffix operations.")]
    public static async Task<string> RenameFamilies(
        RevitConnectionManager revit,
        [Description("Operation: prefix | suffix | findReplace. Default: prefix")] string? operation = null,
        [Description("Prefix string (for prefix operation)")] string? prefix = null,
        [Description("Suffix string (for suffix operation)")] string? suffix = null,
        [Description("Text to find (for findReplace operation)")] string? findText = null,
        [Description("Replacement text (for findReplace operation)")] string? replaceText = null,
        [Description("Categories to restrict the rename (e.g. Doors, Windows)")] string[]? categories = null,
        [Description("Also rename the family types. Default: false")] bool? renameTypes = null,
        [Description("Preview without writing. Default: true")] bool? dryRun = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (operation != null) p["operation"] = operation;
        if (prefix != null) p["prefix"] = prefix;
        if (suffix != null) p["suffix"] = suffix;
        if (findText != null) p["findText"] = findText;
        if (replaceText != null) p["replaceText"] = replaceText;
        if (categories != null) p["categories"] = new JArray(categories);
        if (renameTypes != null) p["renameTypes"] = renameTypes;
        if (dryRun != null) p["dryRun"] = dryRun;
        var result = await revit.ExecuteAsync("rename_families", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "tag_rooms"), Description("Tag rooms in the active view. Operates on the active view only — activate the correct view first.")]
    public static async Task<string> TagRooms(
        RevitConnectionManager revit,
        [Description("Use leader on tags. Default: false")] bool? useLeader = null,
        [Description("Room IDs to tag (optional; tags all rooms in view when omitted)")] long[]? roomIds = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (useLeader != null) p["useLeader"] = useLeader;
        if (roomIds != null) p["roomIds"] = new JArray(roomIds.Cast<object>().ToArray());
        var result = await revit.ExecuteAsync("tag_rooms", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "tag_walls"), Description("Tag walls at their midpoints in the active view. Operates on the active view only. Tags all walls by default, or a subset via wallIds.")]
    public static async Task<string> TagWalls(
        RevitConnectionManager revit,
        [Description("Use leader on tags. Default: false")] bool? useLeader = null,
        [Description("Tag orientation: horizontal | vertical. Default: horizontal")] string? orientation = null,
        [Description("Tag type (FamilySymbol) element ID. Default: first available wall tag type")] long? tagTypeId = null,
        [Description("JSON array of wall element IDs to tag. Omit to tag all walls in the view")] string? wallIds = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (useLeader != null) p["useLeader"] = useLeader;
        if (orientation != null) p["orientation"] = orientation;
        if (tagTypeId != null) p["tagTypeId"] = tagTypeId;
        if (wallIds != null) p["wallIds"] = JArray.Parse(wallIds);
        var result = await revit.ExecuteAsync("tag_walls", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "tag_elements"), Description("Tag elements in a view with tagTypeId or their category's loaded tag. Skips elements already tagged there. linkInstanceId: elements and rooms of a link. Rooms of this model: tag_rooms. exampleTagId: plan the view's doors like that tag (preview), then apply with planDigest + approve.")]
    public static async Task<string> TagElements(
        RevitConnectionManager revit,
        [Description("Element ids, at most 1000")] long[]? elementIds = null,
        [Description("View id; default the active view")] long? viewId = null,
        [Description("A tag placed the way the user wants: plan the untagged doors like it")] long? exampleTagId = null,
        [Description("With exampleTagId: the planDigest of the preview the user approved")] string? planDigest = null,
        [Description("With exampleTagId: door ids the user approved")] long[]? approve = null,
        [Description("With exampleTagId: false applies the approved doors. Default true")] bool? dryRun = null,
        [Description("Tag type id; default the category's tag")] long? tagTypeId = null,
        [Description("Offset from the element [right, up] mm in the view")] double[]? offset = null,
        [Description("Add a leader")] bool? leader = null,
        [Description("horizontal | vertical")] string? orientation = null,
        [Description("Skip elements already tagged in the view. Default true")] bool? skipTagged = null,
        [Description("Link instance id: elementIds are ids in that link")] long? linkInstanceId = null,
        [Description("JSON array, exact places: [{id (element), head, end, elbow, straighten}] as in edit_tags")] string? placements = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (elementIds != null) p["elementIds"] = new JArray(elementIds.Cast<object>().ToArray());
        if (viewId != null) p["viewId"] = viewId;
        if (exampleTagId != null) p["exampleTagId"] = exampleTagId;
        if (planDigest != null) p["planDigest"] = planDigest;
        if (approve != null) p["approve"] = new JArray(approve.Cast<object>().ToArray());
        if (dryRun != null) p["dryRun"] = dryRun;
        if (tagTypeId != null) p["tagTypeId"] = tagTypeId;
        if (offset != null) p["offset"] = new JArray(offset.Cast<object>().ToArray());
        if (leader != null) p["leader"] = leader;
        if (orientation != null) p["orientation"] = orientation;
        if (skipTagged != null) p["skipTagged"] = skipTagged;
        if (linkInstanceId != null) p["linkInstanceId"] = linkInstanceId;
        if (placements != null) p["placements"] = JArray.Parse(placements);
        var result = await revit.ExecuteAsync("tag_elements", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "edit_tags"), Description("Existing tags in a view. get: text, tagged element, head, leader end, elbow, head box, and what covers what (tags, leaders, doors). set: move them. Points are [right, up] mm as in view_crop, or [x, y, z] model mm.")]
    public static async Task<string> EditTags(
        RevitConnectionManager revit,
        [Description("get | set. Default get")] string? action = null,
        [Description("View id; default the active view")] long? viewId = null,
        [Description("get: only these tags")] long[]? tagIds = null,
        [Description("set: JSON array [{id, head?, end?, elbow?, leader?, attached?, orientation?, straighten? (horizontal|vertical|elbow), target? (element id, for tags with several leaders)}]")] string? edits = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (action != null) p["action"] = action;
        if (viewId != null) p["viewId"] = viewId;
        if (tagIds != null) p["tagIds"] = new JArray(tagIds.Cast<object>().ToArray());
        if (edits != null) p["edits"] = JArray.Parse(edits);
        var result = await revit.ExecuteAsync("edit_tags", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "create_spot_elevations"), Description("Place spot elevations on the highest upward face under each point. Prefix/suffix are drawn: spots without a leader get a zero-length one.")]
    public static async Task<string> CreateSpotElevations(
        RevitConnectionManager revit,
        [Description("JSON array: [{elementId, point:[x,y] mm, prefix?, suffix?}]")] string spots,
        [Description("View id; default the active view")] long? viewId = null,
        [Description("Default prefix")] string? prefix = null,
        [Description("Default suffix")] string? suffix = null,
        [Description("Draw a leader to offset")] bool? leader = null,
        [Description("Leader end from the point [right, up] mm in the view. Default [500, 500]")] double[]? offset = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["spots"] = JArray.Parse(spots) };
        if (viewId != null) p["viewId"] = viewId;
        if (prefix != null) p["prefix"] = prefix;
        if (suffix != null) p["suffix"] = suffix;
        if (leader != null) p["leader"] = leader;
        if (offset != null) p["offset"] = new JArray(offset.Cast<object>().ToArray());
        var result = await revit.ExecuteAsync("create_spot_elevations", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "edit_text_notes"), Description("Edit text notes. notes: per note text, type, position, width, align. Or find/replace across viewId or the model; keeps formatting; dryRun previews.")]
    public static async Task<string> EditTextNotes(
        RevitConnectionManager revit,
        [Description("JSON array: [{id, text?, type? (name or id), position?:[x,y(,z)] mm, width? mm, align?: left|center|right}]")] string? notes = null,
        [Description("Text to find")] string? find = null,
        [Description("Replacement text")] string? replace = null,
        [Description("find: limit to this view")] long? viewId = null,
        [Description("find: match case")] bool? matchCase = null,
        [Description("find: whole words only")] bool? wholeWord = null,
        [Description("Preview without changing")] bool? dryRun = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (notes != null) p["notes"] = JArray.Parse(notes);
        if (find != null) p["find"] = find;
        if (replace != null) p["replace"] = replace;
        if (viewId != null) p["viewId"] = viewId;
        if (matchCase != null) p["matchCase"] = matchCase;
        if (wholeWord != null) p["wholeWord"] = wholeWord;
        if (dryRun != null) p["dryRun"] = dryRun;
        var result = await revit.ExecuteAsync("edit_text_notes", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "filled_region_types"), Description("Filled region types. list (with region counts), create (name, fromTypeName?), set, assign (regionIds to a type). Patterns by name or \"solid\"; colors \"#RRGGBB\".")]
    public static async Task<string> FilledRegionTypes(
        RevitConnectionManager revit,
        [Description("list | create | set | assign")] string action = "list",
        [Description("Type id (set, assign)")] long? typeId = null,
        [Description("Type name (set, assign)")] string? typeName = null,
        [Description("create: new name; set: rename")] string? name = null,
        [Description("create: type to copy")] string? fromTypeName = null,
        [Description("Foreground pattern name, \"solid\" or \"none\"")] string? foregroundPattern = null,
        [Description("Foreground color #RRGGBB")] string? foregroundColor = null,
        [Description("Background pattern name, \"solid\" or \"none\"")] string? backgroundPattern = null,
        [Description("Background color #RRGGBB")] string? backgroundColor = null,
        [Description("Boundary line weight 1-16")] int? lineWeight = null,
        [Description("Masking")] bool? masking = null,
        [Description("assign: filled region ids")] long[]? regionIds = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (typeId != null) p["typeId"] = typeId;
        if (typeName != null) p["typeName"] = typeName;
        if (name != null) p["name"] = name;
        if (fromTypeName != null) p["fromTypeName"] = fromTypeName;
        if (foregroundPattern != null) p["foregroundPattern"] = foregroundPattern;
        if (foregroundColor != null) p["foregroundColor"] = foregroundColor;
        if (backgroundPattern != null) p["backgroundPattern"] = backgroundPattern;
        if (backgroundColor != null) p["backgroundColor"] = backgroundColor;
        if (lineWeight != null) p["lineWeight"] = lineWeight;
        if (masking != null) p["masking"] = masking;
        if (regionIds != null) p["regionIds"] = new JArray(regionIds.Cast<object>().ToArray());
        var result = await revit.ExecuteAsync("filled_region_types", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "wipe_empty_tags"), Description("Find and remove empty or orphaned tags")]
    public static async Task<string> WipeEmptyTags(
        RevitConnectionManager revit,
        [Description("Preview changes without applying. Default: true")] bool dryRun = true,
        [Description("View element ID to search in")] long? viewId = null,
        [Description("JSON array of category names to filter")] string? categories = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["dryRun"] = dryRun };
        if (viewId != null) p["viewId"] = viewId;
        if (categories != null) p["categories"] = JArray.Parse(categories);
        var result = await revit.ExecuteAsync("wipe_empty_tags", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "set_material_properties"), Description("Set identity, appearance, product info, and asset assignments on Revit materials. Each request is a FLAT object keyed by materialId plus any of: name, color (#RRGGBB), transparency, shininess, smoothness, materialClass, materialCategory, description, manufacturer, model, url, cost, mark, keynote, comments, appearanceAssetId, structuralAssetId, thermalAssetId (asset ids: 0/-1 clears).")]
    public static async Task<string> SetMaterialProperties(
        RevitConnectionManager revit,
        [Description("JSON array of flat requests, e.g. [{\"materialId\":123,\"color\":\"#FF0000\",\"appearanceAssetId\":456}]")] string requests,
        [Description("Preview changes without applying. Default: true")] bool? dryRun = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["requests"] = JArray.Parse(requests) };
        if (dryRun != null) p["dryRun"] = dryRun;
        var result = await revit.ExecuteAsync("set_material_properties", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "modify_schedule"), Description("Modify a schedule: add_field, remove_field, set_sorting, clear_sorting, set_filter (replaces that field's filter; returns all filters), clear_filter, set_field (hidden, columnHeading, displayType), set_totals (grand totals), rename.")]
    public static async Task<string> ModifySchedule(
        RevitConnectionManager revit,
        [Description("add_field | remove_field | set_sorting | clear_sorting | set_filter | clear_filter | set_field | set_totals | rename. Default add_field")] string? action = null,
        [Description("Schedule element ID (alternative to scheduleName)")] long? scheduleId = null,
        [Description("Schedule name (alternative to scheduleId)")] string? scheduleName = null,
        [Description("Field names for add_field/remove_field")] string[]? fieldNames = null,
        [Description("Sort field specs as JSON array: [{fieldName, sortOrder: \"ascending\"|\"descending\"}]")] string? sortFields = null,
        [Description("Field to filter on (set_filter); must be in the schedule")] string? filterField = null,
        [Description("set_filter operator: equal | not_equal | greater | less | contains | begins_with | ends_with | has_value | is_empty. Default: equal")] string? filterType = null,
        [Description("Filter value for set_filter")] string? filterValue = null,
        [Description("set_filter: keep the field's existing filters and add this one")] bool? addFilter = null,
        [Description("Field for set_field")] string? fieldName = null,
        [Description("set_field: hide the column")] bool? hidden = null,
        [Description("set_field: column heading")] string? columnHeading = null,
        [Description("set_field: standard | totals | minmax | min | max")] string? displayType = null,
        [Description("set_totals: show grand totals")] bool? grandTotal = null,
        [Description("set_totals: grand total title")] string? grandTotalTitle = null,
        [Description("set_totals: show the grand total count")] bool? grandTotalCount = null,
        [Description("New schedule name (rename)")] string? newName = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (action != null) p["action"] = action;
        if (scheduleId != null) p["scheduleId"] = scheduleId;
        if (scheduleName != null) p["scheduleName"] = scheduleName;
        if (fieldNames != null) p["fieldNames"] = new JArray(fieldNames);
        if (sortFields != null) p["sortFields"] = JArray.Parse(sortFields);
        if (filterField != null) p["filterField"] = filterField;
        if (filterType != null) p["filterType"] = filterType;
        if (filterValue != null) p["filterValue"] = filterValue;
        if (addFilter != null) p["addFilter"] = addFilter;
        if (fieldName != null) p["fieldName"] = fieldName;
        if (hidden != null) p["hidden"] = hidden;
        if (columnHeading != null) p["columnHeading"] = columnHeading;
        if (displayType != null) p["displayType"] = displayType;
        if (grandTotal != null) p["grandTotal"] = grandTotal;
        if (grandTotalTitle != null) p["grandTotalTitle"] = grandTotalTitle;
        if (grandTotalCount != null) p["grandTotalCount"] = grandTotalCount;
        if (newName != null) p["newName"] = newName;
        var result = await revit.ExecuteAsync("modify_schedule", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "send_code_to_revit"), Description("LAST RESORT: run C# in Revit, only when no dedicated tool fits (check find_tools; e.g. get_geometry, set_element_parameters, ai_element_filter) and the user has given explicit consent. Sandboxed; Revit asks the user to confirm unless they turned that off. Revit 2023/2024 compile C# 5 (no $\"\", ?., nameof, out var, pattern matching, reused local names); 2025+ current C#. BuiltInParameter names vary by Revit version. No family editing. Globals: document, uiDocument, app, failures (IFailuresPreprocessor, e.g. SketchEditScope.Commit(failures)), files (ReadAllText/WriteAllText/GetFiles... under Documents, Desktop, temp, model folder; ImagesFolder = export_view_image output). Open transactions and edit scopes are closed for you. Errors give the line and statement. Scope collectors to a view or category: whole-model annotation scans can freeze Revit. Return only the data you need.")]
    public static async Task<string> SendCodeToRevit(
        RevitConnectionManager revit,
        [Description("C# method body; end with return")] string? code = null,
        [Description("auto: a transaction is opened for you (group if the code opens its own, manual for edit scopes). manual: open your own. group: yours merge into one undo. readonly: everything rolled back")] string? transactionMode = "auto",
        [Description("Class members (helper methods, nested classes) the code can call")] string? members = null,
        [Description("Return a job id after this many seconds and keep running (get_job_result)")] int? waitSeconds = null,
        [Description("Keep the script for reuse under scriptName (first comment line = what it does)")] bool? reusable = false,
        [Description("Script file name")] string? scriptName = null,
        [Description("Run a kept script by name instead of code; 'list' lists them")] string? savedScript = null,
        [Description("Inputs the script reads as the JObject global args")] JsonElement? args = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (code != null) p["code"] = code;
        if (savedScript != null) p["savedScript"] = savedScript;
        if (args is { ValueKind: JsonValueKind.Object } a) p["args"] = JObject.Parse(a.GetRawText());
        if (transactionMode != null) p["transactionMode"] = transactionMode;
        if (members != null) p["members"] = members;
        if (waitSeconds != null) p["waitSeconds"] = waitSeconds;
        if (reusable != null) p["reusable"] = reusable;
        if (scriptName != null) p["scriptName"] = scriptName;
        var result = await revit.ExecuteAsync("send_code_to_revit", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "get_job_result", ReadOnly = true), Description("Result of a call that timed out or was given waitSeconds. Works while Revit is busy.")]
    public static async Task<string> GetJobResult(
        RevitConnectionManager revit,
        [Description("Job id from the timeout or waitSeconds reply")] string jobId,
        CancellationToken ct = default)
    {
        var result = await revit.ExecuteAsync("get_job_result", new JObject { ["jobId"] = jobId }, 30, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "get_shared_parameters"), Description("List all project parameters with their bindings and categories, optionally filtered by category.")]
    public static async Task<string> GetSharedParameters(
        RevitConnectionManager revit,
        [Description("Category filter (e.g. OST_Walls); empty for all")] string? categoryFilter = null,
        [Description("Strip per-parameter description. Default: true")] bool compact = true,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (categoryFilter != null) p["categoryFilter"] = categoryFilter;
        var result = await revit.ExecuteAsync("get_shared_parameters", p, ct);
        return ToolResponseShaper.Shape("get_shared_parameters", result, compact, summaryOnly: false).ToLean();
    }

    [McpServerTool(Name = "lines_per_view_count"), Description("Count detail lines per view (single document pass, safe on any model size) plus a project-wide model line count. Model lines have no owner view, so they are reported once at project level, not per view.")]
    public static async Task<string> LinesPerViewCount(
        RevitConnectionManager revit,
        [Description("Only report views at or above this detail-line count. Default: 0")] int? threshold = null,
        [Description("Count detail lines. Default: true")] bool? includeDetailLines = null,
        [Description("Count model lines (project-wide total). Default: true")] bool? includeModelLines = null,
        [Description("Max views returned. Default: 200")] int? limit = null,
        [Description("Time budget in milliseconds before returning partial results. Default: 15000")] int? timeBudgetMs = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (threshold != null) p["threshold"] = threshold;
        if (includeDetailLines != null) p["includeDetailLines"] = includeDetailLines;
        if (includeModelLines != null) p["includeModelLines"] = includeModelLines;
        if (limit != null) p["limit"] = limit;
        if (timeBudgetMs != null) p["timeBudgetMs"] = timeBudgetMs;
        var result = await revit.ExecuteAsync("lines_per_view_count", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "list_family_sizes"), Description("List loaded families with type/instance counts and, when includeSize=true, the family file size in KB measured by exporting each family to a temp file. Disabled by default because exporting is slow on models with many families.")]
    public static async Task<string> ListFamilySizes(
        RevitConnectionManager revit,
        [Description("Max families returned. Default: 50")] int? limit = null,
        [Description("Sort by: instanceCount | typeCount | name | sizeKB. Default: instanceCount. Note: sizeKB sort requires includeSize=true and forces size measurement on every family (slow on large models).")] string? sortBy = null,
        [Description("Categories to restrict the list")] string[]? categories = null,
        [Description("If true, measure each returned family's file size in KB. Default false. Cost: ~50-200ms per family (one EditFamily + temp save round-trip).")] bool? includeSize = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (limit != null) p["limit"] = limit;
        if (sortBy != null) p["sortBy"] = sortBy;
        if (categories != null) p["categories"] = new JArray(categories);
        if (includeSize != null) p["includeSize"] = includeSize;
        var result = await revit.ExecuteAsync("list_family_sizes", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "list_schedulable_fields"), Description("Discover available schedulable fields for a category.")]
    public static async Task<string> ListSchedulableFields(
        RevitConnectionManager revit,
        [Description("Category name (e.g. OST_Rooms). Default: OST_Rooms")] string? categoryName = null,
        [Description("Schedule type: regular | key_schedule | material_takeoff (aliases: key, material-takeoff). Default: regular")] string? scheduleType = null,
        [Description("Return a compact payload. Default: true")] bool compact = true,
        [Description("Return names/counts only. Default: false")] bool summaryOnly = false,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (categoryName != null) p["categoryName"] = categoryName;
        if (scheduleType != null) p["scheduleType"] = scheduleType;
        var result = await revit.ExecuteAsync("list_schedulable_fields", p, ct);
        return ToolResponseShaper.Shape("list_schedulable_fields", result, compact, summaryOnly).ToLean();
    }

    [McpServerTool(Name = "manage_project_units"), Description("Get or set project units (length, area, volume, angle, etc.). Actions: get, set, list_valid_units.")]
    public static async Task<string> ManageProjectUnits(
        RevitConnectionManager revit,
        [Description("Action: get | set | list_valid_units")] string action = "get",
        [Description("Spec type for set/list_valid_units: length, area, volume, angle, slope, number, currency, mass, force, speed, temperature")] string? specType = null,
        [Description("Unit to set (e.g. meters, millimeters, feet, inches, degrees)")] string? unit = null,
        [Description("Optional display accuracy (e.g. 0.01)")] double? accuracy = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (specType != null) p["specType"] = specType;
        if (unit     != null) p["unit"]     = unit;
        if (accuracy != null) p["accuracy"] = accuracy;
        var result = await revit.ExecuteAsync("manage_project_units", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "manage_additional_settings"), Description("Manage Additional Settings (Manage tab): line styles, line weights, line patterns, fill patterns, halftone/underlay.")]
    public static async Task<string> ManageAdditionalSettings(
        RevitConnectionManager revit,
        [Description("Action: list_line_styles | create_line_style | set_line_style | list_line_weights | list_line_patterns | list_fill_patterns | get_halftone | set_halftone")] string action,
        [Description("Name of the line style (for create/set)")] string? name = null,
        [Description("Line weight number 1-16 (for create/set line style)")] int? lineWeight = null,
        [Description("Line pattern name (for create/set line style, e.g. 'Solid', 'Dash')")] string? linePatternName = null,
        [Description("Color red component 0-255")] int? colorR = null,
        [Description("Color green component 0-255")] int? colorG = null,
        [Description("Color blue component 0-255")] int? colorB = null,
        [Description("Halftone brightness percent 0-100 (for set_halftone)")] int? halftonePercent = null,
        [Description("Underlay brightness percent 0-100 (for set_halftone)")] int? underlayBrightness = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (name            != null) p["name"]              = name;
        if (lineWeight      != null) p["lineWeight"]        = lineWeight;
        if (linePatternName != null) p["linePatternName"]   = linePatternName;
        if (colorR          != null) p["colorR"]            = colorR;
        if (colorG          != null) p["colorG"]            = colorG;
        if (colorB          != null) p["colorB"]            = colorB;
        if (halftonePercent    != null) p["halftonePercent"]    = halftonePercent;
        if (underlayBrightness != null) p["underlayBrightness"] = underlayBrightness;
        var result = await revit.ExecuteAsync("manage_additional_settings", p, ct);
        return result.ToLean();
    }
}
