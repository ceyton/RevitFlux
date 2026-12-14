using System.Diagnostics;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Server.Connection;

/// <summary>A running RevitFlux add-in, as its file in ~/.revitflux/instances describes it.</summary>
public sealed record RevitInstance(int Pid, string Version, string Title, string Pipe, int? Port, string Key);

/// <summary>Finds the Revits that run RevitFlux and picks the one calls go to.</summary>
public static class RevitInstances
{
    public static string DefaultFolder => Path.Combine(
        Environment.GetEnvironmentVariable("REVITFLUX_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".revitflux"),
        "instances");

    /// <summary>
    /// Instances whose process still runs. Files left by a Revit that crashed are deleted.
    /// </summary>
    public static List<RevitInstance> List(string folder, Func<int, bool>? isAlive = null)
    {
        isAlive ??= IsRevitRunning;
        var found = new List<RevitInstance>();
        string[] files;
        try { files = Directory.GetFiles(folder, "*.json"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return found; }

        foreach (var file in files)
        {
            RevitInstance? instance;
            try { instance = Parse(File.ReadAllText(file)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (instance == null) continue;
            if (!isAlive(instance.Pid))
            {
                try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                continue;
            }
            found.Add(instance);
        }
        found.Sort((a, b) => a.Pid.CompareTo(b.Pid));
        return found;
    }

    internal static RevitInstance? Parse(string json)
    {
        try
        {
            var o = JObject.Parse(json);
            var pid = o["pid"]?.Value<int>() ?? 0;
            var pipe = o["pipe"]?.ToString();
            var key = o["key"]?.ToString();
            if (pid <= 0 || string.IsNullOrEmpty(pipe) || string.IsNullOrEmpty(key)) return null;
            return new RevitInstance(pid, o["version"]?.ToString() ?? "", o["title"]?.ToString() ?? "", pipe, o["port"]?.Value<int?>(), key);
        }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>
    /// The instance to use: the chosen one while it runs, else the only one, else the one whose
    /// window is highest in the window stack (the Revit the user had in front last).
    /// Null when none runs, or several run and none has a window.
    /// </summary>
    public static RevitInstance? Pick(IReadOnlyList<RevitInstance> live, int? chosen, IReadOnlyList<int> windowOrder)
    {
        if (chosen is int pid && live.FirstOrDefault(i => i.Pid == pid) is { } kept) return kept;
        if (live.Count == 1) return live[0];
        foreach (var owner in windowOrder)
            if (live.FirstOrDefault(i => i.Pid == owner) is { } front) return front;
        return null;
    }

    /// <summary>Lean list for the model: one row per Revit.</summary>
    public static JObject Describe(IReadOnlyList<RevitInstance> live, int? current) => new()
    {
        ["instances"] = new JArray(live.Select(i => new JObject
        {
            ["pid"] = i.Pid,
            ["version"] = i.Version,
            ["title"] = i.Title,
            ["current"] = i.Pid == current
        })),
        ["count"] = live.Count
    };

    private static bool IsRevitRunning(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && p.ProcessName.Equals("Revit", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Process ids of visible top-level windows, front first.</summary>
    public static IReadOnlyList<int> WindowOrder()
    {
        var order = new List<int>();
        if (!OperatingSystem.IsWindows()) return order;
        EnumWindows((hwnd, _) =>
        {
            if (IsWindowVisible(hwnd) && GetWindowThreadProcessId(hwnd, out var pid) != 0 && !order.Contains((int)pid))
                order.Add((int)pid);
            return true;
        }, IntPtr.Zero);
        return order;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
}
