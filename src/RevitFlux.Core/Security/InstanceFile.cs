using System;
using System.IO;
using Newtonsoft.Json;

namespace RevitFlux.Core.Security;

/// <summary>
/// What one running RevitFlux add-in tells the server: where to connect and which key to send.
/// One file per Revit process in ~/.revitflux/instances, removed when the service stops.
/// </summary>
public sealed class InstanceInfo
{
    [JsonProperty("pid")] public int Pid { get; set; }
    [JsonProperty("version")] public string Version { get; set; } = "";
    [JsonProperty("title")] public string Title { get; set; } = "";
    [JsonProperty("pipe")] public string Pipe { get; set; } = "";
    /// <summary>TCP port this instance also listens on; null when another Revit holds it.</summary>
    [JsonProperty("port", NullValueHandling = NullValueHandling.Ignore)] public int? Port { get; set; }
    [JsonProperty("key")] public string Key { get; set; } = "";
    [JsonProperty("started")] public DateTime Started { get; set; }
}

public static class InstanceFile
{
    public static string DefaultFolder => Path.Combine(CortexSettings.HomeFolder, "instances");

    public static string PipeName(int pid) => "RevitFlux." + pid;

    public static string PathFor(string folder, int pid) => Path.Combine(folder, pid + ".json");

    /// <summary>Writes through a temporary file, so a reader never sees half a file.</summary>
    public static void Write(string folder, InstanceInfo info)
    {
        Directory.CreateDirectory(folder);
        var path = PathFor(folder, info.Pid);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonConvert.SerializeObject(info));
        if (File.Exists(path)) File.Replace(temp, path, null);
        else File.Move(temp, path);
    }

    public static void Remove(string folder, int pid)
    {
        try { File.Delete(PathFor(folder, pid)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
