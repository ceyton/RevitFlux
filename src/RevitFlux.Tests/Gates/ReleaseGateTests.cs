using System.Diagnostics;
using System.Xml.Linq;
using Xunit;

namespace RevitFlux.Tests.Gates;

/// <summary>Release gates that need no Revit: one version everywhere, and deploy.ps1 installs,
/// verifies, backs up, rolls back and uninstalls in an isolated folder without touching data.</summary>
public class ReleaseGateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rf-deploy-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "deploy.ps1"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("deploy.ps1 not found above the test output");
    }

    private static string Version() =>
        XDocument.Load(Path.Combine(RepoRoot(), "src", "Directory.Build.props")).Descendants("RevitFluxVersion").Single().Value;

    [Fact]
    public void OneVersion_ForCoreToolsPluginServerAndReadme()
    {
        var v = new Version(Version() + ".0");
        // Read from the files: loading plugin types would need the Revit API.
        foreach (var dll in new[] { "RevitFlux.Core.dll", "RevitFlux.Plugin.dll", "RevitFlux.Server.dll" })
            Assert.Equal(v, System.Reflection.AssemblyName.GetAssemblyName(Path.Combine(AppContext.BaseDirectory, dll)).Version);
        Assert.Contains($"version-{Version()}-blue", File.ReadAllText(Path.Combine(RepoRoot(), "README.md")));
        Assert.Contains($"Version {Version()},", File.ReadAllText(Path.Combine(RepoRoot(), "README.md")));
    }

    private (int code, string output) Deploy(string args)
    {
        var info = new ProcessStartInfo("powershell.exe",
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{Path.Combine(RepoRoot(), "deploy.ps1")}\" -SkipBuild -From \"{Path.Combine(_root, "publish")}\" -AddinsRoot \"{Path.Combine(_root, "Addins")}\" -HomeRoot \"{Path.Combine(_root, "home")}\" {args}")
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(info)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(120_000);
        return (p.ExitCode, output);
    }

    /// <summary>A fake publish folder made of the real built assemblies (they carry the version).</summary>
    private void Publish(string marker)
    {
        var bin = AppContext.BaseDirectory;
        var addin = Directory.CreateDirectory(Path.Combine(_root, "publish", "2026")).FullName;
        var server = Directory.CreateDirectory(Path.Combine(_root, "publish", "server")).FullName;
        File.Copy(Path.Combine(bin, "RevitFlux.Plugin.dll"), Path.Combine(addin, "RevitFlux.Plugin.dll"), true);
        File.Copy(Path.Combine(bin, "RevitFlux.Core.dll"), Path.Combine(addin, "RevitFlux.Core.dll"), true);
        File.Copy(Path.Combine(bin, "RevitFlux.Server.dll"), Path.Combine(server, "RevitFlux.Server.dll"), true);
        File.WriteAllText(Path.Combine(addin, "marker.txt"), marker);
        File.WriteAllText(Path.Combine(server, "marker.txt"), marker);
    }

    [Fact]
    public void Deploy_InstallsVerifiesBacksUpRollsBackAndUninstalls_KeepingData()
    {
        if (!OperatingSystem.IsWindows()) return;
        var addin = Path.Combine(_root, "Addins", "2026", "RevitFlux");
        var server = Path.Combine(_root, "home", "server");
        var data = Directory.CreateDirectory(Path.Combine(_root, "home", "standards")).FullName;
        File.WriteAllText(Path.Combine(data, "Office.standard.json"), "{}");
        File.WriteAllText(Path.Combine(_root, "home", "settings.json"), "{\"Port\":8090}");

        Publish("first");
        var first = Deploy("-RevitVersion 2026");
        Assert.True(first.code == 0, first.output);
        Assert.Equal("first", File.ReadAllText(Path.Combine(addin, "marker.txt")));
        Assert.True(File.Exists(Path.Combine(_root, "Addins", "2026", "RevitFlux.addin")));
        Assert.Contains("Installed RevitFlux " + Version(), first.output);

        Publish("second");
        Assert.Equal(0, Deploy("-RevitVersion 2026").code);
        Assert.Equal("second", File.ReadAllText(Path.Combine(server, "marker.txt")));
        Assert.Equal("first", File.ReadAllText(Path.Combine(addin + ".backup", "marker.txt")));

        // A build of another version is refused before anything installed is touched.
        Publish("third");
        var wrong = Deploy("-RevitVersion 2026 -ExpectedVersion 9.9.9");
        Assert.NotEqual(0, wrong.code);
        Assert.Contains("Nothing was installed", wrong.output);
        Assert.Equal("second", File.ReadAllText(Path.Combine(addin, "marker.txt")));

        // Rollback puts the previous install back.
        Assert.Equal(0, Deploy("-RevitVersion 2026 -Rollback").code);
        Assert.Equal("first", File.ReadAllText(Path.Combine(addin, "marker.txt")));
        Assert.Equal("first", File.ReadAllText(Path.Combine(server, "marker.txt")));

        // Uninstall removes the add-in and server; settings and standards stay.
        Assert.Equal(0, Deploy("-RevitVersion 2026 -Uninstall").code);
        Assert.False(Directory.Exists(addin));
        Assert.False(Directory.Exists(server));
        Assert.False(File.Exists(Path.Combine(_root, "Addins", "2026", "RevitFlux.addin")));
        Assert.True(File.Exists(Path.Combine(data, "Office.standard.json")));
        Assert.True(File.Exists(Path.Combine(_root, "home", "settings.json")));
    }
}
