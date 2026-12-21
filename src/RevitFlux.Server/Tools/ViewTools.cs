using System.ComponentModel;
using System.Linq;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using RevitFlux.Server.Connection;

namespace RevitFlux.Server.Tools;

[McpServerToolType]
public static class ViewTools
{
    [McpServerTool(Name = "create_view"), Description("Create a new view in Revit: floor plan, ceiling plan, section, elevation, drafting, or 3D view.")]
    public static async Task<string> CreateView(
        RevitConnectionManager revit,
        [Description("Type of view to create: FloorPlan, CeilingPlan, Section, Elevation, Drafting, ThreeD, Camera (perspective, needs eye and target)")] string viewType,
        [Description("Level name (e.g. 'L1 - Block 43') — preferred for floor/ceiling plans")] string? levelName = null,
        [Description("Level element ID (alternative to levelName)")] long? levelId = null,
        [Description("Name for the new view")] string? name = null,
        [Description("View scale denominator, e.g. 100 for 1:100. Default: 100")] int? scale = null,
        [Description("Detail level: Coarse, Medium, Fine. Default: Coarse")] string? detailLevel = null,
        [Description("Origin X in mm (for Section/Elevation). Default: 0")] double? originX = null,
        [Description("Origin Y in mm (for Section/Elevation). Default: 0")] double? originY = null,
        [Description("Origin Z in mm (for Section/Elevation). Default: 0")] double? originZ = null,
        [Description("Section/Elevation looks: north | south | east | west (model Y is north), or [x,y] for any angle. Default: north")] string? direction = null,
        [Description("View template element ID to apply on creation (optional)")] long? templateId = null,
        [Description("View template name to apply on creation (alternative to templateId)")] string? templateName = null,
        [Description("Activate the crop box. Default: unchanged")] bool? cropActive = null,
        [Description("Crop rectangle min corner as JSON {\"x\":mm,\"y\":mm} (in the view plane). Requires cropMax")] string? cropMin = null,
        [Description("Crop rectangle max corner as JSON {\"x\":mm,\"y\":mm}. Requires cropMin")] string? cropMax = null,
        [Description("Camera: eye point [x, y, z] mm")] double[]? eye = null,
        [Description("Camera: point looked at [x, y, z] mm")] double[]? target = null,
        [Description("Section: line start [x, y] mm, the left side of the drawing (instead of origin and direction)")] double[]? lineStart = null,
        [Description("Section: line end [x, y] mm")] double[]? lineEnd = null,
        [Description("Section by line: look to the left | right of the line. Default left")] string? side = null,
        [Description("Elevation: look square at this wall")] long? wallId = null,
        [Description("The link wallId is in")] long? linkInstanceId = null,
        [Description("Section/Elevation: width mm")] double? width = null,
        [Description("Section/Elevation: [bottom, top] model heights mm")] double[]? zRange = null,
        [Description("Section/Elevation: far clip mm")] double? depth = null,
        [Description("View type name, e.g. a project's own section type")] string? viewFamilyType = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["viewType"] = viewType };
        if (eye != null) p["eye"] = new JArray(eye.Cast<object>().ToArray());
        if (target != null) p["target"] = new JArray(target.Cast<object>().ToArray());
        if (levelName != null) p["levelName"] = levelName;
        if (levelId != null) p["levelId"] = levelId;
        if (name != null) p["name"] = name;
        if (scale != null) p["scale"] = scale;
        if (detailLevel != null) p["detailLevel"] = detailLevel;
        if (originX != null) p["originX"] = originX;
        if (originY != null) p["originY"] = originY;
        if (originZ != null) p["originZ"] = originZ;
        if (direction != null) p["direction"] = direction.TrimStart().StartsWith('[') ? JArray.Parse(direction) : direction;
        if (lineStart != null) p["lineStart"] = new JArray(lineStart.Cast<object>().ToArray());
        if (lineEnd != null) p["lineEnd"] = new JArray(lineEnd.Cast<object>().ToArray());
        if (side != null) p["side"] = side;
        if (wallId != null) p["wallId"] = wallId;
        if (linkInstanceId != null) p["linkInstanceId"] = linkInstanceId;
        if (width != null) p["width"] = width;
        if (zRange != null) p["zRange"] = new JArray(zRange.Cast<object>().ToArray());
        if (depth != null) p["depth"] = depth;
        if (viewFamilyType != null) p["viewFamilyType"] = viewFamilyType;
        if (templateId != null) p["templateId"] = templateId;
        if (templateName != null) p["templateName"] = templateName;
        if (cropActive != null) p["cropActive"] = cropActive;
        if (cropMin != null) p["cropMin"] = JObject.Parse(cropMin);
        if (cropMax != null) p["cropMax"] = JObject.Parse(cropMax);
        var result = await revit.ExecuteAsync("create_view", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "duplicate_view"), Description("Duplicate an existing view in Revit.")]
    public static async Task<string> DuplicateView(
        RevitConnectionManager revit,
        [Description("Element ID of the view to duplicate")] long viewId,
        [Description("Duplicate option: Duplicate, AsDependent, WithDetailing")] string? duplicateOption = "Duplicate",
        CancellationToken ct = default)
    {
        var p = new JObject { ["viewIds"] = new JArray(viewId) };
        if (duplicateOption != null) p["duplicateOption"] = duplicateOption;
        var result = await revit.ExecuteAsync("duplicate_view", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "get_current_view_info"), Description("Get information about the currently active view in Revit.")]
    public static async Task<string> GetCurrentViewInfo(
        RevitConnectionManager revit,
        CancellationToken ct = default)
    {
        var result = await revit.ExecuteAsync("get_current_view_info", new JObject(), ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "get_current_view_elements"), Description("List elements visible in a view (default: the active view).")]
    public static async Task<string> GetCurrentViewElements(
        RevitConnectionManager revit,
        [Description("View id; default the active view")] long? viewId = null,
        [Description("Maximum number of elements to return")] int? limit = 50,
        [Description("Model categories (OST_ or display names)")] string[]? modelCategoryList = null,
        [Description("Annotation categories (e.g. OST_Dimensions, Text Notes)")] string[]? annotationCategoryList = null,
        [Description("Old form of modelCategoryList")] string? categoryFilter = null,
        [Description("Return only id and these: name, category, typeName, familyName, location, Length or parameter names")] string[]? fields = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (viewId != null) p["viewId"] = viewId;
        if (limit != null) p["limit"] = limit;
        if (modelCategoryList != null) p["modelCategoryList"] = new JArray(modelCategoryList);
        if (annotationCategoryList != null) p["annotationCategoryList"] = new JArray(annotationCategoryList);
        if (categoryFilter != null && modelCategoryList == null) p["modelCategoryList"] = new JArray(categoryFilter);
        if (categoryFilter != null) p["categoryFilter"] = categoryFilter;
        if (fields != null) p["fields"] = new JArray(fields);
        var result = await revit.ExecuteAsync("get_current_view_elements", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "create_view_filter"), Description("Create, apply, or list parameter-based view filters. action=create|apply|list. A filter carries one rule (parameterName/filterRule/filterValue) or several via the rules array combined with AND/OR (logic). apply: filterId+viewId, optional overrides. list with viewId: the filters applied to that view.")]
    public static async Task<string> CreateViewFilter(
        RevitConnectionManager revit,
        [Description("Action: create | apply | list. Default: create")] string? action = null,
        [Description("Filter name (for create)")] string? filterName = null,
        [Description("Category names for create (e.g. [\"Walls\", \"Floors\"])")] string[]? categoryNames = null,
        [Description("Parameter name to filter on (single-rule create)")] string? parameterName = null,
        [Description("Filter rule (single-rule create): equals | not_equals | contains | begins_with | ends_with | greater_than | less_than")] string? filterRule = null,
        [Description("Value to compare against (single-rule create)")] string? filterValue = null,
        [Description("Multi-rule create: JSON array of {parameterName, rule, value}")] string? rules = null,
        [Description("Combine multiple rules with: and | or. Default: and")] string? logic = null,
        [Description("Filter id (for apply)")] long? filterId = null,
        [Description("View id (for apply)")] long? viewId = null,
        [Description("Override color R 0-255 (for apply)")] int? overrideR = null,
        [Description("Override color G 0-255 (for apply)")] int? overrideG = null,
        [Description("Override color B 0-255 (for apply)")] int? overrideB = null,
        [Description("apply: overrides JSON, keys as in view_graphics")] string? overrides = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (action != null) p["action"] = action;
        if (filterName != null) p["filterName"] = filterName;
        if (categoryNames != null) p["categoryNames"] = new JArray(categoryNames);
        if (parameterName != null) p["parameterName"] = parameterName;
        if (filterRule != null) p["filterRule"] = filterRule;
        if (filterValue != null) p["filterValue"] = filterValue;
        if (rules != null) p["rules"] = JArray.Parse(rules);
        if (logic != null) p["logic"] = logic;
        if (filterId != null) p["filterId"] = filterId;
        if (viewId != null) p["viewId"] = viewId;
        if (overrideR != null) p["overrideR"] = overrideR;
        if (overrideG != null) p["overrideG"] = overrideG;
        if (overrideB != null) p["overrideB"] = overrideB;
        if (overrides != null) p["overrides"] = JObject.Parse(overrides);
        var result = await revit.ExecuteAsync("create_view_filter", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "override_graphics"), Description("Override element graphics in a view. colorR/G/B colors all lines and fills (cut included); overrides sets lines, fills and cut separately.")]
    public static async Task<string> OverrideGraphics(
        RevitConnectionManager revit,
        [Description("Element IDs to override")] long[] elementIds,
        [Description("Action: set | reset. Default: set")] string? action = null,
        [Description("View ID (optional; uses active view when 0)")] long? viewId = null,
        [Description("Color red channel 0-255")] int? colorR = null,
        [Description("Color green channel 0-255")] int? colorG = null,
        [Description("Color blue channel 0-255")] int? colorB = null,
        [Description("Transparency 0-100")] int? transparency = null,
        [Description("Apply halftone")] bool? isHalftone = null,
        [Description("Projection line weight 1-16")] int? projectionLineWeight = null,
        [Description("JSON, keys: color, lineColor, fillColor, projectionLineColor/Weight/Pattern, cutLineColor/Weight/Pattern, surfaceColor/Pattern, cutFillColor/Pattern, halftone, transparency. Colors \"#RRGGBB\"; patterns \"solid\" or a name")] string? overrides = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["elementIds"] = new JArray(elementIds.Cast<object>().ToArray()) };
        if (action != null) p["action"] = action;
        if (viewId != null) p["viewId"] = viewId;
        if (colorR != null) p["colorR"] = colorR;
        if (colorG != null) p["colorG"] = colorG;
        if (colorB != null) p["colorB"] = colorB;
        if (transparency != null) p["transparency"] = transparency;
        if (isHalftone != null) p["isHalftone"] = isHalftone;
        if (projectionLineWeight != null) p["projectionLineWeight"] = projectionLineWeight;
        if (overrides != null) p["overrides"] = JObject.Parse(overrides);
        var result = await revit.ExecuteAsync("override_graphics", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "view_graphics"), Description("V/G of a view or view template. get: hidden or overridden categories and applied filters. set_category / reset_category: visibility and overrides for categories. set_filter (adds it if needed) / remove_filter.")]
    public static async Task<string> ViewGraphics(
        RevitConnectionManager revit,
        [Description("get | set_category | reset_category | set_filter | remove_filter")] string action = "get",
        [Description("View or template id; default the active view")] long? viewId = null,
        [Description("Category names (OST_ or display names)")] string[]? categories = null,
        [Description("Filter id (set_filter/remove_filter)")] long? filterId = null,
        [Description("Filter name, instead of filterId")] string? filterName = null,
        [Description("Show (true) or hide (false)")] bool? visible = null,
        [Description("set_filter: enable or disable the filter")] bool? enabled = null,
        [Description("JSON, keys: color, lineColor, fillColor, projectionLineColor/Weight/Pattern, cutLineColor/Weight/Pattern, surfaceColor/Pattern, surfaceBackgroundColor/Pattern, cutFillColor/Pattern, cutBackgroundColor/Pattern, halftone, transparency. Colors \"#RRGGBB\"; patterns \"solid\" or a name")] string? overrides = null,
        [Description("Start from no overrides instead of merging into the current ones")] bool? replace = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (viewId != null) p["viewId"] = viewId;
        if (categories != null) p["categories"] = new JArray(categories);
        if (filterId != null) p["filterId"] = filterId;
        if (filterName != null) p["filterName"] = filterName;
        if (visible != null) p["visible"] = visible;
        if (enabled != null) p["enabled"] = enabled;
        if (overrides != null) p["overrides"] = JObject.Parse(overrides);
        if (replace != null) p["replace"] = replace;
        var result = await revit.ExecuteAsync("view_graphics", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "view_crop"), Description("Get or set a view's crop in view mm (right/up from the crop origin): box, shape, annotation crop, a plan's rotation; far clip, and a section's line in plan mm. Returns origin and directions.")]
    public static async Task<string> ViewCrop(
        RevitConnectionManager revit,
        [Description("get | set")] string action = "get",
        [Description("View id; default the active view")] long? viewId = null,
        [Description("Crop range along the view's right direction [min, max] mm")] double[]? right = null,
        [Description("Crop range along the view's up direction [min, max] mm")] double[]? up = null,
        [Description("Far clip offset mm (sections, elevations)")] double? farClip = null,
        [Description("Section only: new line start [x, y] mm")] double[]? lineStart = null,
        [Description("Section only: new line end [x, y] mm")] double[]? lineEnd = null,
        [Description("Crop the view")] bool? cropActive = null,
        [Description("Show the crop region")] bool? cropVisible = null,
        [Description("Detach the scope box that controls the crop")] bool? clearScopeBox = null,
        [Description("Shaped crop: JSON corners [[right,up],...] in view mm, or \"rectangle\" to remove the shape")] string? shape = null,
        [Description("Plans: degrees counterclockwise from model X to the view's right direction (0 = not turned). Applied before right, up and shape")] double? rotation = null,
        [Description("true | false | offset in paper mm | JSON {left, right, top, bottom}")] string? annotationCrop = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (viewId != null) p["viewId"] = viewId;
        if (right != null) p["right"] = new JArray(right.Cast<object>().ToArray());
        if (up != null) p["up"] = new JArray(up.Cast<object>().ToArray());
        if (farClip != null) p["farClip"] = farClip;
        if (lineStart != null || lineEnd != null)
            p["line"] = new JObject
            {
                ["start"] = lineStart == null ? null : new JArray(lineStart.Cast<object>().ToArray()),
                ["end"] = lineEnd == null ? null : new JArray(lineEnd.Cast<object>().ToArray()),
            };
        if (cropActive != null) p["cropActive"] = cropActive;
        if (cropVisible != null) p["cropVisible"] = cropVisible;
        if (clearScopeBox != null) p["clearScopeBox"] = clearScopeBox;
        if (shape != null) p["shape"] = shape.TrimStart().StartsWith('[') ? JArray.Parse(shape) : shape.Trim('"', ' ');
        if (rotation != null) p["rotation"] = rotation;
        if (annotationCrop != null) p["annotationCrop"] = JToken.Parse(annotationCrop);
        var result = await revit.ExecuteAsync("view_crop", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "export_view_image"), Description("Export a view or sheet to a PNG/JPG file and return its path. right/up (view mm, as in view_crop) export only that region; the model is not changed. viewIds exports several, named <namePrefix>_<sheet number or view name>, over earlier files of that name.")]
    public static async Task<string> ExportViewImage(
        RevitConnectionManager revit,
        [Description("View or sheet id; default the active view")] long? viewId = null,
        [Description("Image width in pixels, 200-8000. Default 1600")] int? pixelSize = null,
        [Description("png | jpg. Default png")] string? format = null,
        [Description("Output folder; default %TEMP%\\RevitFlux\\images")] string? folder = null,
        [Description("Region along the view's right direction [min, max] mm")] double[]? right = null,
        [Description("Region along the view's up direction [min, max] mm")] double[]? up = null,
        [Description("Several views or sheets")] long[]? viewIds = null,
        [Description("Start of the file names")] string? namePrefix = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (viewId != null) p["viewId"] = viewId;
        if (pixelSize != null) p["pixelSize"] = pixelSize;
        if (format != null) p["format"] = format;
        if (folder != null) p["folder"] = folder;
        if (right != null) p["right"] = new JArray(right.Cast<object>().ToArray());
        if (up != null) p["up"] = new JArray(up.Cast<object>().ToArray());
        if (viewIds != null) p["viewIds"] = new JArray(viewIds.Cast<object>().ToArray());
        if (namePrefix != null) p["namePrefix"] = namePrefix;
        var result = await revit.ExecuteAsync("export_view_image", p, 200, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "sheet_compare", ReadOnly = true), Description("Check that sheets look the same after a change. baseline before it: keeps pictures of the sheets. compare after it: per changed sheet the areas in paper mm and a picture with the changes in red. The model is only read.")]
    public static async Task<string> SheetCompare(
        RevitConnectionManager revit,
        [Description("baseline | compare")] string action,
        [Description("Sheets; default all (baseline starts over), or all in the baseline (compare)")] long[]? sheetIds = null,
        [Description("Baseline name. Default sheets")] string? name = null,
        [Description("baseline: picture width in pixels. Default 3000")] int? pixelSize = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        if (sheetIds != null) p["sheetIds"] = new JArray(sheetIds.Cast<object>().ToArray());
        if (name != null) p["name"] = name;
        if (pixelSize != null) p["pixelSize"] = pixelSize;
        var result = await revit.ExecuteAsync("sheet_compare", p, 260, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "create_sheet"), Description("Create a new sheet in the Revit project.")]
    public static async Task<string> CreateSheet(
        RevitConnectionManager revit,
        [Description("Sheet number (e.g. A101)")] string sheetNumber,
        [Description("Sheet name")] string sheetName,
        [Description("Title block type element ID")] long? titleBlockId = null,
        CancellationToken ct = default)
    {
        var p = new JObject
        {
            ["sheetNumber"] = sheetNumber,
            ["sheetName"] = sheetName,
        };
        if (titleBlockId != null) p["titleBlockId"] = titleBlockId;
        var result = await revit.ExecuteAsync("create_sheet", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "place_viewport"), Description("Place a view or a schedule on a sheet, with optional rotation and viewport type. Move it later with sheet_layout.")]
    public static async Task<string> PlaceViewport(
        RevitConnectionManager revit,
        [Description("Sheet element ID")] long sheetId,
        [Description("View or schedule id to place")] long viewId,
        [Description("X of the center, paper mm")] double? positionX = null,
        [Description("Y of the center, paper mm")] double? positionY = null,
        [Description("Rotation: none | clockwise | counterclockwise. Default: none")] string? rotation = null,
        [Description("Viewport type (ElementType) id to apply")] long? viewportTypeId = null,
        CancellationToken ct = default)
    {
        var p = new JObject
        {
            ["sheetId"] = sheetId,
            ["viewId"] = viewId,
        };
        if (positionX != null) p["positionX"] = positionX;
        if (positionY != null) p["positionY"] = positionY;
        if (rotation != null) p["rotation"] = rotation;
        if (viewportTypeId != null) p["viewportTypeId"] = viewportTypeId;
        var result = await revit.ExecuteAsync("place_viewport", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "create_schedule"), Description("Create a new schedule view in Revit.")]
    public static async Task<string> CreateSchedule(
        RevitConnectionManager revit,
        [Description("Schedule name")] string name,
        [Description("Category to schedule (e.g. Walls, Doors, Rooms)")] string category,
        [Description("Parameter fields to include in the schedule")] string[]? fields = null,
        [Description("Schedule type: regular | material_takeoff | key_schedule | sheet_list | view_list. Default: regular")] string? scheduleType = null,
        CancellationToken ct = default)
    {
        var p = new JObject
        {
            ["name"] = name,
            ["categoryName"] = category,
        };
        if (fields != null) p["fields"] = new JArray(fields);
        if (scheduleType != null) p["scheduleType"] = scheduleType;
        var result = await revit.ExecuteAsync("create_schedule", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "get_schedule_data"), Description("Export schedule data as JSON from an existing schedule view.")]
    public static async Task<string> GetScheduleData(
        RevitConnectionManager revit,
        [Description("Schedule view element ID")] long scheduleId,
        [Description("Maximum number of body rows to return. Default: 500")] int? maxRows = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["scheduleId"] = scheduleId };
        if (maxRows != null) p["maxRows"] = maxRows;
        var result = await revit.ExecuteAsync("get_schedule_data", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "create_preset_schedule"), Description("Create a schedule from a predefined template (e.g. RoomFinish, DoorHardware, WallQuantities, WindowSchedule).")]
    public static async Task<string> CreatePresetSchedule(
        RevitConnectionManager revit,
        [Description("Preset template name: RoomFinish, DoorHardware, WallQuantities, WindowSchedule")] string preset,
        [Description("Custom name for the schedule")] string? name = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["preset"] = preset };
        if (name != null) p["name"] = name;
        var result = await revit.ExecuteAsync("create_preset_schedule", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "rename_views"), Description("Batch rename views using find/replace, prefix, or suffix operations.")]
    public static async Task<string> RenameViews(
        RevitConnectionManager revit,
        [Description("Rename operation: addPrefix, addSuffix, findReplace")] string operation,
        [Description("Prefix to add (for addPrefix operation)")] string? prefix = null,
        [Description("Suffix to add (for addSuffix operation)")] string? suffix = null,
        [Description("Text to find (for findReplace operation)")] string? findText = null,
        [Description("Replacement text (for findReplace operation)")] string? replaceText = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["operation"] = operation };
        if (prefix != null) p["prefix"] = prefix;
        if (suffix != null) p["suffix"] = suffix;
        if (findText != null) p["findText"] = findText;
        if (replaceText != null) p["replaceText"] = replaceText;
        var result = await revit.ExecuteAsync("rename_views", p, ct);
        return result.ToLean();
    }

    // ── Viewport & View Template tools ──────────────────────────────────

    [McpServerTool(Name = "sheet_layout"), Description("Layout of a sheet in paper mm. get: viewports, schedules and text with box, center, type, rotation, title; what overlaps; what leaves the title block. set: change them, same report after. A viewport's box is its crop region, without level heads and marks outside it.")]
    public static async Task<string> SheetLayout(
        RevitConnectionManager revit,
        [Description("get | set. Default get")] string? action = null,
        [Description("Sheet id; default the active sheet")] long? sheetId = null,
        [Description("set: JSON array [{id, center:[x,y] or topLeft:[x,y], typeId?, rotation? (none|clockwise|counterclockwise), titleOffset:[x,y]? (from the viewport's lower left corner), titleLine? (length)}]")] string? edits = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (action != null) p["action"] = action;
        if (sheetId != null) p["sheetId"] = sheetId;
        if (edits != null) p["edits"] = JArray.Parse(edits);
        var result = await revit.ExecuteAsync("sheet_layout", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "align_viewports"), Description("Align viewports across sheets. 'placement' matches box centers; 'model' matches the box outline min-corner so equal-scale views of the same region line up.")]
    public static async Task<string> AlignViewports(
        RevitConnectionManager revit,
        [Description("Reference viewport element ID")] long sourceViewportId,
        [Description("Viewport IDs to align to the reference")] long[] targetViewportIds,
        [Description("Alignment mode: placement | model. Default: placement")] string? alignMode = null,
        CancellationToken ct = default)
    {
        var p = new JObject
        {
            ["sourceViewportId"] = sourceViewportId,
            ["targetViewportIds"] = new JArray(targetViewportIds.Cast<object>().ToArray()),
        };
        if (alignMode != null) p["alignMode"] = alignMode;
        var result = await revit.ExecuteAsync("align_viewports", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "apply_view_template"), Description("List, apply, or remove view templates from views. action=list|apply|remove.")]
    public static async Task<string> ApplyViewTemplate(
        RevitConnectionManager revit,
        [Description("Action: list | apply | remove. Default: apply")] string? action = null,
        [Description("View IDs to apply/remove template on")] long[]? viewIds = null,
        [Description("Template element ID (for apply)")] long? templateId = null,
        [Description("Template name (alternative to templateId)")] string? templateName = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (action != null) p["action"] = action;
        if (viewIds != null) p["viewIds"] = new JArray(viewIds.Cast<object>().ToArray());
        if (templateId != null) p["templateId"] = templateId;
        if (templateName != null) p["templateName"] = templateName;
        var result = await revit.ExecuteAsync("apply_view_template", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "batch_modify_view_range"), Description("Modify view range offsets (top, cut plane, bottom, view depth) for multiple views. Offsets are in mm.")]
    public static async Task<string> BatchModifyViewRange(
        RevitConnectionManager revit,
        [Description("View IDs to modify")] long[] viewIds,
        [Description("Top offset in mm")] double? topOffset = null,
        [Description("Cut plane offset in mm")] double? cutPlaneOffset = null,
        [Description("Bottom offset in mm")] double? bottomOffset = null,
        [Description("View depth offset in mm")] double? viewDepthOffset = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["viewIds"] = new JArray(viewIds.Cast<object>().ToArray()) };
        if (topOffset != null) p["topOffset"] = topOffset;
        if (cutPlaneOffset != null) p["cutPlaneOffset"] = cutPlaneOffset;
        if (bottomOffset != null) p["bottomOffset"] = bottomOffset;
        if (viewDepthOffset != null) p["viewDepthOffset"] = viewDepthOffset;
        var result = await revit.ExecuteAsync("batch_modify_view_range", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "create_views_from_rooms"), Description("Create callout, section, or elevation views from rooms with a naming pattern.")]
    public static async Task<string> CreateViewsFromRooms(
        RevitConnectionManager revit,
        [Description("Room element IDs")] long[] roomIds,
        [Description("View type: callout | section | elevation. Default: callout")] string? viewType = null,
        [Description("Boundary offset in mm. Default: 500")] double? offset = null,
        [Description("View scale denominator (e.g. 50 for 1:50). Default: 50")] int? scale = null,
        [Description("Naming pattern with {RoomNumber} and {RoomName} placeholders. Default: '{RoomNumber} - {RoomName}'")] string? namingPattern = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["roomIds"] = new JArray(roomIds.Cast<object>().ToArray()) };
        if (viewType != null) p["viewType"] = viewType;
        if (offset != null) p["offset"] = offset;
        if (scale != null) p["scale"] = scale;
        if (namingPattern != null) p["namingPattern"] = namingPattern;
        var result = await revit.ExecuteAsync("create_views_from_rooms", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "manage_unplaced_views"), Description("List or delete views that are not placed on any sheet")]
    public static async Task<string> ManageUnplacedViews(
        RevitConnectionManager revit,
        [Description("Action to perform: list or delete")] string action = "list",
        CancellationToken ct = default)
    {
        var p = new JObject { ["action"] = action };
        var result = await revit.ExecuteAsync("manage_unplaced_views", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "manage_view_templates"), Description("View templates: list, duplicate, delete, rename; create_from_view (viewId); convert_type copies a template's detail level, scale, category V/G and filters to a template of targetViewType.")]
    public static async Task<string> ManageViewTemplates(
        RevitConnectionManager revit,
        [Description("list | duplicate | delete | rename | create_from_view | convert_type. Default: list")] string? action = null,
        [Description("Filter templates by view type (for list)")] string? filterViewType = null,
        [Description("Template IDs (for duplicate/delete)")] long[]? templateIds = null,
        [Description("Template ID (rename, duplicate, convert_type)")] long? templateId = null,
        [Description("New name")] string? newName = null,
        [Description("create_from_view: the view; convert_type: a view of the target type")] long? viewId = null,
        [Description("convert_type: FloorPlan | CeilingPlan | Section | Elevation | ThreeD | ...")] string? targetViewType = null,
        [Description("create_from_view: assign the new template to the view")] bool? assign = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (action != null) p["action"] = action;
        if (filterViewType != null) p["filterViewType"] = filterViewType;
        if (templateIds != null) p["templateIds"] = new JArray(templateIds.Cast<object>().ToArray());
        if (templateId != null) p["templateId"] = templateId;
        if (newName != null) p["newName"] = newName;
        if (viewId != null) p["viewId"] = viewId;
        if (targetViewType != null) p["targetViewType"] = targetViewType;
        if (assign != null) p["assign"] = assign;
        var result = await revit.ExecuteAsync("manage_view_templates", p, ct);
        return result.ToLean();
    }

    // ── Sheet tools ─────────────────────────────────────────────────────

    [McpServerTool(Name = "batch_create_sheets"), Description("Create multiple sheets with title blocks and optional view placement. sheets is a JSON array: [{number, name, titleBlockName?, viewIds?}].")]
    public static async Task<string> BatchCreateSheets(
        RevitConnectionManager revit,
        [Description("JSON array of sheet specs: [{number, name, titleBlockName?, viewIds?}]")] string sheets,
        [Description("Default title block family-type name used when a sheet spec omits titleBlockName")] string? defaultTitleBlockName = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["sheets"] = JArray.Parse(sheets) };
        if (defaultTitleBlockName != null) p["defaultTitleBlockName"] = defaultTitleBlockName;
        var result = await revit.ExecuteAsync("batch_create_sheets", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "create_placeholder_sheets"), Description("Create, list, convert, or delete placeholder sheets. action=create|list|convert|delete.")]
    public static async Task<string> CreatePlaceholderSheets(
        RevitConnectionManager revit,
        [Description("Action: create | list | convert | delete. Default: create")] string? action = null,
        [Description("JSON array of sheet specs for create: [{number, name}]")] string? sheets = null,
        [Description("Sheet IDs (for convert/delete)")] long[]? sheetIds = null,
        [Description("Title block type element ID (for convert)")] long? titleBlockId = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (action != null) p["action"] = action;
        if (sheets != null) p["sheets"] = JArray.Parse(sheets);
        if (sheetIds != null) p["sheetIds"] = new JArray(sheetIds.Cast<object>().ToArray());
        if (titleBlockId != null) p["titleBlockId"] = titleBlockId;
        var result = await revit.ExecuteAsync("create_placeholder_sheets", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "duplicate_sheet_with_content"), Description("Duplicate a sheet including annotations and detail items")]
    public static async Task<string> DuplicateSheetWithContent(
        RevitConnectionManager revit,
        [Description("Element ID of the sheet to duplicate")] long sheetId,
        [Description("New sheet number")] string? newNumber = null,
        [Description("New sheet name")] string? newName = null,
        [Description("Number of copies. Default: 1")] int? copies = null,
        [Description("Duplicate placed views as well. Default: true")] bool? duplicateViews = null,
        [Description("Keep legends on the new sheets. Default: true")] bool? keepLegends = null,
        [Description("Keep schedules on the new sheets. Default: true")] bool? keepSchedules = null,
        [Description("Copy source sheet revisions. Default: false")] bool? copyRevisions = null,
        [Description("Prefix applied to generated sheet numbers")] string? sheetNumberPrefix = null,
        [Description("Suffix applied to generated sheet numbers")] string? sheetNumberSuffix = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["sheetId"] = sheetId };
        if (newNumber != null) p["newNumber"] = newNumber;
        if (newName != null) p["newName"] = newName;
        if (copies != null) p["copies"] = copies;
        if (duplicateViews != null) p["duplicateViews"] = duplicateViews;
        if (keepLegends != null) p["keepLegends"] = keepLegends;
        if (keepSchedules != null) p["keepSchedules"] = keepSchedules;
        if (copyRevisions != null) p["copyRevisions"] = copyRevisions;
        if (sheetNumberPrefix != null) p["sheetNumberPrefix"] = sheetNumberPrefix;
        if (sheetNumberSuffix != null) p["sheetNumberSuffix"] = sheetNumberSuffix;
        var result = await revit.ExecuteAsync("duplicate_sheet_with_content", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "duplicate_sheet_with_views"), Description("Duplicate a sheet N times with configurable view duplication options.")]
    public static async Task<string> DuplicateSheetWithViews(
        RevitConnectionManager revit,
        [Description("Sheet element ID to duplicate")] long sheetId,
        [Description("Number of copies. Default: 1")] int? copies = null,
        [Description("Duplicate placed views as well. Default: true")] bool? duplicateViews = null,
        [Description("Keep legends on the new sheets. Default: true")] bool? keepLegends = null,
        [Description("Keep schedules on the new sheets. Default: true")] bool? keepSchedules = null,
        [Description("Prefix applied to new sheet numbers")] string? newSheetNumberPrefix = null,
        [Description("View duplicate option: Duplicate | DuplicateWithDetailing | DuplicateAsDependent. Default: DuplicateWithDetailing")] string? viewDuplicateOption = null,
        CancellationToken ct = default)
    {
        var p = new JObject { ["sheetId"] = sheetId };
        if (copies != null) p["copies"] = copies;
        if (duplicateViews != null) p["duplicateViews"] = duplicateViews;
        if (keepLegends != null) p["keepLegends"] = keepLegends;
        if (keepSchedules != null) p["keepSchedules"] = keepSchedules;
        if (newSheetNumberPrefix != null) p["newSheetNumberPrefix"] = newSheetNumberPrefix;
        if (viewDuplicateOption != null) p["viewDuplicateOption"] = viewDuplicateOption;
        var result = await revit.ExecuteAsync("duplicate_sheet_with_views", p, ct);
        return result.ToLean();
    }

    // ── Schedule tools ──────────────────────────────────────────────────

    [McpServerTool(Name = "delete_schedule"), Description("Delete a schedule by ID or name")]
    public static async Task<string> DeleteSchedule(
        RevitConnectionManager revit,
        [Description("Schedule element ID")] long? scheduleId = null,
        [Description("Schedule name")] string? scheduleName = null,
        CancellationToken ct = default)
    {
        var p = new JObject();
        if (scheduleId != null) p["scheduleId"] = scheduleId;
        if (scheduleName != null) p["scheduleName"] = scheduleName;
        var result = await revit.ExecuteAsync("delete_schedule", p, ct);
        return result.ToLean();
    }

    [McpServerTool(Name = "duplicate_schedule"), Description("Duplicate a schedule with a new name")]
    public static async Task<string> DuplicateSchedule(
        RevitConnectionManager revit,
        [Description("Schedule element ID to duplicate")] long scheduleId,
        [Description("Name for the duplicated schedule")] string newName,
        CancellationToken ct = default)
    {
        var p = new JObject { ["scheduleId"] = scheduleId, ["newName"] = newName };
        var result = await revit.ExecuteAsync("duplicate_schedule", p, ct);
        return result.ToLean();
    }
}
