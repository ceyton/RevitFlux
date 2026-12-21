using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitFlux.Core.Security;

/// <summary>
/// Which loaded assemblies a script is compiled against first. The compiler reads every one it is
/// given, and Revit with its add-ins has hundreds loaded: measured with 227 of them, one small
/// script took 1.7 s to compile, with the few it needs 0.16 s.
/// </summary>
public static class ScriptReferences
{
    /// <summary>
    /// The Revit API, RevitFlux, JSON and .NET itself. Copies of System libraries that other add-ins
    /// bring are left out: <paramref name="location"/> tells them apart.
    /// </summary>
    public static bool IsBasic(string name, string location, string windowsFolder)
    {
        if (name is "RevitAPI" or "RevitAPIUI" or "Newtonsoft.Json" || name.StartsWith("RevitFlux.", StringComparison.OrdinalIgnoreCase)) return true;
        var framework = name is "mscorlib" or "netstandard" or "System" or "Microsoft.CSharp" or "WindowsBase" or "PresentationCore" or "PresentationFramework"
            || name.StartsWith("System.", StringComparison.OrdinalIgnoreCase);
        return framework && location.StartsWith(windowsFolder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Compiler errors that a missing reference can cause; anything else is the script's own.</summary>
    private static readonly HashSet<string> Missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "CS0006", "CS0012", "CS0103", "CS0234", "CS0246", "CS0400", "CS0616", "CS1061", "CS1069", "CS1070", "CS7069"
    };

    public static bool MayNeedMore(IEnumerable<string> errorNumbers) => errorNumbers.Any(Missing.Contains);
}
