using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Core.Security;

/// <summary>
/// User-editable settings persisted at ~/.revitflux/settings.json.
/// Missing file or parse errors return defaults (all opt-in features disabled).
/// </summary>
public class CortexSettings
{
    /// <summary>
    /// When false (default), send_code_to_revit is refused at the tool-invocation boundary.
    /// The user must explicitly enable dynamic code execution via settings.json or the
    /// Revit plugin Settings UI. This is a hard gate, not a soft warning.
    /// </summary>
    [JsonProperty("EnableCodeExecution")]
    public bool EnableCodeExecution { get; set; } = false;

    /// <summary>
    /// When true, send_code_to_revit runs without the in-Revit confirmation. Off by default and
    /// only meaningful while <see cref="EnableCodeExecution"/> is on. Sandbox, read-only mode
    /// and audit logging still apply.
    /// </summary>
    [JsonProperty("SkipScriptConfirmation")]
    public bool SkipScriptConfirmation { get; set; } = false;

    /// <summary>Extra folders the script files helper may read and write, besides Documents,
    /// Desktop, Downloads, temp and the open model's folder.</summary>
    [JsonProperty("ScriptFolders")]
    public string[] ScriptFolders { get; set; } = new string[0];

    /// <summary>Where the user last dragged the status panel: left, top in device pixels. Empty: bottom right.</summary>
    [JsonProperty("StatusPanelPosition")]
    public int[] StatusPanelPosition { get; set; } = new int[0];

    /// <summary>Keep anonymized call timings in ~/.revitflux/metrics (tool, action, ms, sizes;
    /// never arguments, ids or names; never sent anywhere). On by default.</summary>
    [JsonProperty("CollectMetrics")]
    public bool CollectMetrics { get; set; } = true;

    /// <summary>TCP port for plugin-to-server communication.</summary>
    [JsonProperty("Port")]
    public int Port { get; set; } = 8090;

    /// <summary>Data folder. REVITFLUX_HOME overrides it (used by the tests).</summary>
    public static string HomeFolder
    {
        get
        {
            var home = Environment.GetEnvironmentVariable("REVITFLUX_HOME");
            return !string.IsNullOrWhiteSpace(home) ? home! : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".revitflux");
        }
    }

    public static string DefaultPath => Path.Combine(HomeFolder, "settings.json");

    public static CortexSettings Load(string? path = null)
    {
        var file = path ?? DefaultPath;
        try
        {
            if (!File.Exists(file)) return new CortexSettings();
            var json = File.ReadAllText(file);
            return JsonConvert.DeserializeObject<CortexSettings>(json) ?? new CortexSettings();
        }
        catch
        {
            return new CortexSettings();
        }
    }

    public void Save(string? path = null)
    {
        var file = path ?? DefaultPath;
        var dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(file, JsonConvert.SerializeObject(this, Formatting.Indented));
    }

    /// <summary>
    /// Merge-writes ONLY the EnableCodeExecution flag into the settings file,
    /// preserving every other key (e.g. DisabledTools, Port) that this strongly-typed
    /// class does not model. Use this instead of <see cref="Save"/> from the settings UI,
    /// where a full re-serialize would silently drop keys owned by other pages.
    /// </summary>
    public static void SetEnableCodeExecution(bool enabled, string? path = null) =>
        SetFlag("EnableCodeExecution", enabled, path);

    /// <summary>Merge-writes ONLY the SkipScriptConfirmation flag.</summary>
    public static void SetSkipScriptConfirmation(bool skip, string? path = null) =>
        SetFlag("SkipScriptConfirmation", skip, path);

    private static void SetFlag(string key, bool value, string? path)
    {
        var file = path ?? DefaultPath;
        JObject root;
        try
        {
            root = File.Exists(file) ? JObject.Parse(File.ReadAllText(file)) : new JObject();
        }
        catch
        {
            root = new JObject();
        }

        root[key] = value;

        var dir = Path.GetDirectoryName(file);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(file, root.ToString(Formatting.Indented));
    }
}
