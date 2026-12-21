using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RevitFlux.Core.Security;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.CodeExecution;

/// <summary>
/// The <c>files</c> script global: plain file access limited to user folders. Scripts may not
/// use System.IO directly, so this is the only way they read or write files. Hidden folders in
/// the user profile (.revitflux, .ssh, ...) and AppData stay out of reach, so a script cannot
/// change RevitFlux settings.
/// </summary>
public sealed class ScriptFiles
{
    private readonly string? _modelFolder;

    public ScriptFiles(string? modelPath)
    {
        try
        {
            if (!string.IsNullOrEmpty(modelPath) && !modelPath!.StartsWith(@"\\", StringComparison.Ordinal))
                _modelFolder = Path.GetDirectoryName(Path.GetFullPath(modelPath));
        }
        catch { }
    }

    public string ReadAllText(string path) => File.ReadAllText(Check(path));
    public string[] ReadAllLines(string path) => File.ReadAllLines(Check(path));
    public void WriteAllText(string path, string text) => File.WriteAllText(Check(path), text);
    public void WriteAllLines(string path, IEnumerable<string> lines) => File.WriteAllLines(Check(path), lines);
    public void AppendAllText(string path, string text) => File.AppendAllText(Check(path), text);
    public bool Exists(string path) => File.Exists(Check(path)) || Directory.Exists(Check(path));
    public void CreateDirectory(string path) => Directory.CreateDirectory(Check(path));
    public string[] GetFiles(string folder, string pattern = "*") => Directory.GetFiles(Check(folder), pattern);
    public void Delete(string path) => File.Delete(Check(path));

    /// <summary>Where export_view_image writes its pictures; made when missing.</summary>
    public string ImagesFolder
    {
        get { return Directory.CreateDirectory(WorkFolders.Images).FullName; }
    }

    /// <summary>Returns the full path, or throws with the allowed folders named.</summary>
    public string Check(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("files: path is empty");
        var full = Path.GetFullPath(path);
        if (!Allowed(full))
            throw new UnauthorizedAccessException(
                "files: '" + full + "' is outside the allowed folders (Documents, Desktop, Downloads, temp, " +
                "files.ImagesFolder, the model's folder, or ScriptFolders in ~/.revitflux/settings.json).");
        return full;
    }

    private bool Allowed(string full)
    {
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        if (Under(full, CortexSettings.HomeFolder)) return false; // settings, logs, scripts
        if (Under(full, _modelFolder)) return true;
        // Inside Revit the temp folder is one per session, so name our own lasting one too.
        if (Under(full, WorkFolders.Temp)) return true;
        foreach (var extra in CortexSettings.Load().ScriptFolders ?? new string[0])
            if (Under(full, extra)) return true;

        if (!PathSafety.TryResolveSafe(full, out _, out _)) return false;

        // PathSafety allows the whole user profile; keep its hidden folders and AppData out.
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile) && Under(full, profile) && !Under(full, Path.GetTempPath()))
        {
            var rest = full.Substring(profile.TrimEnd('\\').Length).TrimStart('\\');
            var first = rest.Split('\\').FirstOrDefault() ?? "";
            if (first.StartsWith(".", StringComparison.Ordinal)
                || first.Equals("AppData", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static bool Under(string full, string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        try
        {
            var r = Path.GetFullPath(root).TrimEnd('\\') + "\\";
            return (full.TrimEnd('\\') + "\\").StartsWith(r, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
