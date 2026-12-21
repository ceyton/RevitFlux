using System;
using System.Linq;
using System.Reflection;
using ModelContextProtocol.Server;
using RevitFlux.Server.Tools;
using Xunit;

namespace RevitFlux.Tests.Server
{
    /// <summary>Tools added for the canopy fixes keep their names and key parameters.</summary>
    public class CanopyToolContractTests
    {
        [Theory]
        [InlineData(typeof(ViewTools), "view_crop", new[] { "action", "viewId", "right", "up", "farClip", "lineStart", "lineEnd", "shape", "rotation", "annotationCrop" })]
        [InlineData(typeof(ViewTools), "create_view", new[] { "direction", "lineStart", "lineEnd", "side", "wallId", "linkInstanceId", "width", "zRange", "depth", "viewFamilyType" })]
        [InlineData(typeof(ElementTools), "operate_element", new[] { "elementIds", "action", "viewIds" })]
        [InlineData(typeof(ViewTools), "sheet_layout", new[] { "action", "sheetId", "edits" })]
        [InlineData(typeof(ViewTools), "export_view_image", new[] { "viewId", "pixelSize", "format", "folder", "right", "up", "viewIds", "namePrefix" })]
        [InlineData(typeof(ViewTools), "sheet_compare", new[] { "action", "sheetIds", "name", "pixelSize" })]
        [InlineData(typeof(ViewTools), "view_graphics", new[] { "action", "viewId", "categories", "filterId", "overrides" })]
        [InlineData(typeof(ViewTools), "manage_view_templates", new[] { "action", "templateId", "viewId", "targetViewType" })]
        [InlineData(typeof(ProjectTools), "tag_elements", new[] { "elementIds", "viewId", "tagTypeId", "offset", "leader", "linkInstanceId", "placements" })]
        [InlineData(typeof(ProjectTools), "edit_tags", new[] { "action", "viewId", "tagIds", "edits" })]
        [InlineData(typeof(CreationTools), "datum_extents", new[] { "action", "viewId", "datumIds", "range", "margin", "stub", "reset", "bubbles", "toViewIds" })]
        [InlineData(typeof(ProjectTools), "create_spot_elevations", new[] { "spots", "viewId", "prefix", "suffix", "leader" })]
        [InlineData(typeof(ProjectTools), "edit_text_notes", new[] { "notes", "find", "replace", "viewId", "dryRun" })]
        [InlineData(typeof(ProjectTools), "filled_region_types", new[] { "action", "typeName", "foregroundPattern", "foregroundColor", "regionIds" })]
        [InlineData(typeof(RevitFlux.Server.Tools.GeometryTools), "edit_sketch", new[] { "elementIds", "boundary", "offset" })]
        public void Tool_IsExposedWithItsParameters(Type type, string toolName, string[] parameters)
        {
            var method = Assert.Single(type.GetMethods(BindingFlags.Public | BindingFlags.Static),
                m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name == toolName);
            var names = method.GetParameters().Select(p => p.Name).ToList();
            foreach (var p in parameters) Assert.Contains(p, names);
        }
    }
}
