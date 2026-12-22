using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Tools;

/// <summary>What a call can do to the model, the computer and RevitFlux itself.</summary>
[Flags]
public enum ToolEffects
{
    None = 0,
    /// <summary>Reads the model.</summary>
    Read = 1,
    /// <summary>Changes what is shown for now: the selection, the active view, temporary hide or isolate.</summary>
    View = 2,
    Create = 4,
    Modify = 8,
    Delete = 16,
    /// <summary>Reads a file its arguments name.</summary>
    ReadFile = 32,
    /// <summary>Leaves a file on the computer.</summary>
    WriteFile = 64,
    /// <summary>Changes what RevitFlux keeps or how it behaves: rules, notes, approvals, dialog answers.</summary>
    Local = 128,
    /// <summary>Runs code, or other tools.</summary>
    Code = 256,

    Model = Create | Modify | Delete,
    Everything = Read | View | Model | ReadFile | WriteFile | Local | Code
}

/// <summary>
/// The effects of every tool, per action where they differ. It needs no Revit, so a graph file
/// can be judged anywhere, and it never takes a file's word for what a tool does. An action that
/// is not listed counts as the worst the tool can do; a tool that is not listed can do anything.
/// <see cref="ToolSafetyAttribute"/> still decides read-only mode, where an export is a read:
/// here an export is a file written.
/// </summary>
public static class EffectCatalog
{
    private const ToolEffects Read = ToolEffects.Read, View = ToolEffects.View, Create = ToolEffects.Create, Modify = ToolEffects.Modify,
        Delete = ToolEffects.Delete, ReadFile = ToolEffects.ReadFile, WriteFile = ToolEffects.WriteFile, Local = ToolEffects.Local;

    private sealed class Entry
    {
        public ToolEffects All;
        public Dictionary<string, ToolEffects> Actions = new Dictionary<string, ToolEffects>(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly Dictionary<string, Entry> Tools = Build();

    /// <summary>The names of all classified tools.</summary>
    public static IEnumerable<string> Names => Tools.Keys;

    public static bool Knows(string? tool) => tool != null && Tools.ContainsKey(tool);

    /// <summary>The most a tool can do, whatever its arguments.</summary>
    public static ToolEffects Of(string? tool) => tool != null && Tools.TryGetValue(tool, out var e) ? e.All : ToolEffects.Everything;

    /// <summary>What this call can do, judged by its final arguments.</summary>
    public static ToolEffects Of(string? tool, JObject? args) =>
        tool != null && Tools.TryGetValue(tool, out var e)
            ? e.Actions.TryGetValue(PreviewPolicy.ActionOf(tool, args), out var effects) ? effects : e.All
            : ToolEffects.Everything;

    /// <summary>True when no action of the tool changes the model, writes a file or changes RevitFlux.</summary>
    public static bool OnlyReads(string? tool) => (Of(tool) & ~(Read | View)) == 0;

    private static Dictionary<string, Entry> Build()
    {
        var tools = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        void Add(ToolEffects effects, params string[] names)
        {
            foreach (var name in names) tools.Add(name, new Entry { All = effects });
        }
        // rest: actions not listed. The tool's worst is everything it lists, and rest.
        void With(string name, ToolEffects rest, params (ToolEffects effects, string actions)[] listed)
        {
            var entry = new Entry { All = listed.Aggregate(rest, (all, l) => all | l.effects) };
            foreach (var (effects, actions) in listed)
                foreach (var action in actions.Split(' ')) entry.Actions.Add(action, effects);
            tools.Add(name, entry);
        }

        Add(Read, "ai_element_filter", "analyze_model_statistics", "audit_families", "check_model_health", "clash_detection",
            "explain_visibility", "export_elements_data", "export_room_data", "filter_by_parameter_value", "find_undimensioned_elements",
            "find_untagged_elements", "get_available_family_types", "get_compound_structure", "get_current_view_elements",
            "get_current_view_info", "get_element_parameters", "get_element_solid_geometry", "get_elements_in_spatial_volume",
            "get_geometry", "get_link_transform", "get_linked_elements", "get_linked_file_instances", "get_material_properties",
            "get_material_quantities", "get_materials", "get_phases", "get_project_info", "get_room_openings", "get_schedule_data",
            "get_selected_elements", "get_selected_linked_elements", "get_shared_parameters", "get_warnings", "get_worksets",
            "lines_per_view_count", "list_family_sizes", "list_schedulable_fields", "measure_between_elements", "model_index",
            "probe_geometry", "project_brief", "say_hello");
        Add(Read | View, "load_selection");

        // Read the model, leave a file.
        Add(Read | WriteFile, "batch_export", "export_families", "export_schedule", "export_shared_parameter_file", "export_to_excel",
            "export_view_image", "sheet_compare");

        // RevitFlux's own rules, notes and approvals.
        Add(Read | Local, "corrections", "decisions", "delegation", "monitors", "write_outcomes", "project_notes", "dialog_answers");

        Add(ToolEffects.Everything, "send_code_to_revit", "batch_execute", "graph", "widget");

        Add(Create, "copy_elements", "create_array", "create_detail_items", "create_dimensions", "create_filled_region",
            "create_filled_regions", "create_floor", "create_line_based_element", "create_material", "create_mep_curves",
            "create_point_based_element", "create_preset_schedule", "create_room", "create_schedule", "create_sheet",
            "create_spot_elevations", "create_structural_framing_system", "create_surface_based_element", "create_text_note",
            "create_view", "duplicate_family_type", "duplicate_material", "duplicate_schedule", "duplicate_sheet_with_content",
            "duplicate_sheet_with_views", "duplicate_view", "place_instances", "place_viewport", "tag_elements", "tag_rooms", "tag_walls");
        Add(Create | Modify, "batch_create_sheets", "create_color_legend", "create_views_from_rooms", "section_box_from_selection");
        Add(Create | WriteFile, "create_family");
        Add(Create | ReadFile, "add_linked_file", "import_table");
        // May write a shared parameter file for Revit to read.
        Add(Create | Modify | WriteFile, "add_shared_parameter");

        Add(Modify, "add_prefix_suffix", "align_link_to_host", "align_viewports", "batch_modify_view_range", "batch_rename",
            "bulk_modify_parameter_values", "change_element_type", "clear_parameter_values", "color_elements", "edit_sketch",
            "edit_text_notes", "fix_visibility", "highlight_linked_element", "match_element_properties", "modify_schedule",
            "move_link_instance", "override_graphics", "pin_unpin_link_instance", "rename_families", "rename_views",
            "renumber_elements", "set_compound_structure", "set_element_parameters", "set_element_phase", "set_element_workset",
            "set_material_properties", "set_project_info", "sync_csv_parameters", "transfer_parameters");
        Add(Modify | ReadFile, "import_from_excel", "reload_linked_file_from");

        Add(Delete, "delete_element", "delete_material", "delete_schedule", "delete_selection", "purge_unused", "wipe_empty_tags");
        // A saved selection with the same name is replaced.
        Add(ToolEffects.Model, "save_selection");

        With("apply_view_template", Modify, (Read, "list"));
        With("audit_model", ToolEffects.Model | Local, (Read, "run standards get"), (Read | Local, "learn"), (Local, "save delete"), (Modify, "fix"));
        With("cad_link_cleanup", Delete, (Read, "list"));
        With("create_grid", ToolEffects.Model, (Create, "create"), (Modify, "rename"), (Delete, "delete"));
        With("create_level", ToolEffects.Model, (Create, "create"), (Modify, "set rename"), (Delete, "delete"));
        With("create_placeholder_sheets", ToolEffects.Model, (Read, "list"), (Create, "create"), (Delete, "delete"));
        With("create_revision", Create | Modify, (Read, "list"), (Create, "create"), (Modify, "set add_to_sheets"));
        With("create_view_filter", Create | Modify, (Read, "list"), (Create, "create"), (Modify, "apply"));
        With("datum_extents", Modify, (Read, "get"));
        With("document", WriteFile, (Read, "state"), (View, "activate_view select show"), (WriteFile, "save"));
        With("drawing_package", Create | Modify | Local, (Read, "rules list plan review"), (Create | Modify, "apply"));
        With("duplicate_system_type", ToolEffects.Model, (Create, "duplicate"), (Modify, "rename"), (Delete, "delete"));
        With("edit_tags", Modify, (Read, "get"));
        // study leaves a drawing of the facade in the RevitFlux folder.
        With("facade_fins", ToolEffects.Model | WriteFile | Local, (Read, "resolve"), (Read | WriteFile, "study"),
            (Local, "lock unlock override"), (ToolEffects.Model, "apply"));
        With("families", ToolEffects.Model, (Read, "types"), (Modify, "replace_type"), (Delete, "unload"));
        With("filled_region_types", Create | Modify, (Read, "list"), (Create, "create"), (Modify, "set"));
        With("load_family", Create | Modify | ReadFile, (Read, "list"), (Create, "duplicate_type"));
        With("manage_additional_settings", Create | Modify, (Read, "get_halftone list_fill_patterns list_line_patterns list_line_styles list_line_weights"),
            (Create, "create_line_style"), (Modify, "set_halftone set_line_style"));
        With("manage_global_parameters", ToolEffects.Model, (Read, "list get"), (Create, "create"),
            (Modify, "set set_formula rename move_up move_down sort"), (Delete, "delete"));
        With("manage_links", Modify | Delete | ReadFile, (Read, "list"), (Modify, "unload"), (Modify | ReadFile, "reload reload_from"), (Delete, "remove"));
        With("manage_phase_filters", Create | Modify, (Read, "list"), (Create, "create"));
        With("manage_project_parameters", ToolEffects.Model | WriteFile, (Read, "list"), (Delete, "delete"));
        With("manage_project_units", Modify, (Read, "get list_valid_units"));
        With("manage_unplaced_views", Delete, (Read, "list"));
        With("manage_view_templates", ToolEffects.Model, (Read, "list"), (Create, "duplicate create_from_view"), (Modify, "rename"), (Delete, "delete"));
        With("manage_worksets", ToolEffects.Model, (Create, "create"), (Modify, "rename"), (Delete, "delete"));
        With("mep_network", Create | Modify, (Read, "connectors open_ends systems"));
        With("modify_element", Create | Modify, (Create, "copy"), (Modify, "move rotate mirror"));
        // selectionbox sets the section box of a 3D view, which stays.
        With("operate_element", Modify | Delete, (View, "select temphide isolate resetisolate"),
            (Modify, "selectionbox setcolor settransparency hide unhide"), (Delete, "delete"));
        With("sheet_layout", Modify, (Read, "get"));
        With("spatial_elements", Create, (Read, "boundaries"));
        With("unit_package", ToolEffects.Model | WriteFile | Local, (Read, "list plan review check"));
        With("view_crop", Modify, (Read, "get"));
        With("view_graphics", Modify, (Read, "get"));
        With("view_sheet_sets", ToolEffects.Model, (Read, "list"), (Delete, "delete"));
        return tools;
    }
}
