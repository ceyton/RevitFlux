using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace RevitFlux.Core.Security;

/// <summary>
/// Which loaded assemblies a script is compiled against first. The compiler reads every one it is
/// given, and Revit with its add-ins has hundreds loaded: measured with 227 of them, one small
/// script took 1.7 s to compile, with the few it needs 0.16 s. In Revit 2024 (575 modules) reading them
/// all took 44 s the first time and 4 s after that.
/// </summary>
public static class ScriptReferences
{
    /// <summary>
    /// The Revit API, RevitFlux, JSON and .NET itself. Copies of System libraries that other add-ins
    /// bring are left out: <paramref name="location"/> tells them apart.
    /// </summary>
    public static bool IsBasic(string name, string location, string windowsFolder)
    {
        if (name is "AdWindows" or "Newtonsoft.Json" || name.StartsWith("RevitAPI", StringComparison.OrdinalIgnoreCase) || name.StartsWith("RevitFlux.", StringComparison.OrdinalIgnoreCase)) return true;
        var framework = name is "mscorlib" or "netstandard" or "System" or "Microsoft.CSharp" or "WindowsBase" or "PresentationCore" or "PresentationFramework"
            || name.StartsWith("System.", StringComparison.OrdinalIgnoreCase);
        return framework && location.StartsWith(windowsFolder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Compiler errors that a missing reference can cause; anything else is the script's own.</summary>
    private static readonly HashSet<string> Missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "CS0012", "CS0103", "CS0234", "CS0246", "CS0400", "CS1069", "CS1070", "CS7069"
    };

    /// <summary>
    /// The loaded assemblies that can hold a name the compiler did not find: scripts write other
    /// libraries' types in full, so the first part of the name is that of the assembly, and a missing
    /// dependency is named by the compiler. A plain typo finds none, and costs no second try.
    /// </summary>
    public static List<string> Wanted(IEnumerable<(string Number, string Text)> errors, IEnumerable<string> loaded)
    {
        var names = errors.Where(e => Missing.Contains(e.Number))
            .SelectMany(e => Regex.Matches(e.Text, "['\"]([A-Za-z_][\\w.]*)").Cast<Match>().Select(m => m.Groups[1].Value))
            .Distinct().ToList();
        return loaded.Where(a => names.Any(n => a.Equals(n, StringComparison.Ordinal) || a.StartsWith(n + ".", StringComparison.Ordinal)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
