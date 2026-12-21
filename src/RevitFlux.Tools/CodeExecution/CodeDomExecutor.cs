// CodeDom executor for .NET Framework 4.8 (Revit 2023/2024)
// On net8+ builds, Roslyn is used instead — this file is excluded via #if.
#if !REVIT2025_OR_GREATER
using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CSharp;
using RevitFlux.Core.Metrics;
using RevitFlux.Core.Results;
using RevitFlux.Core.Security;
using RevitFlux.Core.Tools;

namespace RevitFlux.Tools.CodeExecution;

/// <summary>
/// Compiles and executes C# code using CSharpCodeProvider (CodeDom, C# 5).
/// The assembly and its pdb are written to a temp folder and loaded from there, so runtime
/// errors carry the script line number.
/// </summary>
public static class CodeDomExecutor
{
    private static readonly string BinFolder = Path.Combine(Path.GetTempPath(), "RevitFlux", "scripts-bin");

    public static CortexResult<object> Execute(
        string code,
        ScriptGlobals globals,
        ScriptTransactionMode transactionMode = ScriptTransactionMode.Auto,
        string? members = null)
    {
        Assembly assembly;
        try
        {
            var wrappedCode = ScriptSource.Wrap(code, members);
            Directory.CreateDirectory(BinFolder);
            CleanOldBinaries();

            // Against the few assemblies nearly every script needs; then with those that can hold a name
            // that was not found. All that Revit has loaded would take up to 44 s.
            CompilerResults compileResult;
            using (Phase.Time("compile"))
            {
                var more = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                compileResult = Compile(wrappedCode, more);
                for (var round = 0; round < 3 && compileResult.Errors.HasErrors; round++)
                {
                    var wanted = ScriptReferences.Wanted(
                        compileResult.Errors.Cast<CompilerError>().Where(e => !e.IsWarning).Select(e => (e.ErrorNumber, e.ErrorText)),
                        AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic).Select(a => a.GetName().Name));
                    var before = more.Count;
                    more.UnionWith(wanted);
                    if (more.Count == before) break;
                    compileResult = Compile(wrappedCode, more);
                }
            }

            if (compileResult.Errors.HasErrors)
            {
                var errors = new List<string>();
                foreach (CompilerError err in compileResult.Errors)
                {
                    if (!err.IsWarning)
                        errors.Add($"{ScriptSource.Where(err.FileName, err.Line)}: {err.ErrorText}");
                }
                return CortexResult<object>.Fail(
                    CortexErrorCode.InvalidInput,
                    $"Compilation error:\n{string.Join("\n", errors)}",
                    suggestion: "Revit 2023/2024 scripts compile as C# 5: no $\"\" interpolation, ?. or ?? on members, nameof, expression bodies, out var, pattern matching or local functions. Do not reuse a local name in nested lambdas.");
            }

            assembly = Assembly.LoadFrom(compileResult.PathToAssembly);
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"Compilation failed: {ex.Message}");
        }

        var scopes = new ScriptScopes();
        return ScriptSource.Execute(ScriptSource.Bind(assembly, globals, scopes), globals, transactionMode, scopes,
            code, members);
    }

    private static CompilerResults Compile(string source, HashSet<string> more)
    {
        var parameters = new CompilerParameters
        {
            GenerateInMemory = false,
            GenerateExecutable = false,
            IncludeDebugInformation = true,
            OutputAssembly = Path.Combine(BinFolder, "rf_" + Guid.NewGuid().ToString("N") + ".dll"),
        };

        // Add references from loaded assemblies, deduplicated by simple
        // assembly name to avoid conflicts from other Revit add-ins.
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var seenReferences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                if (asm.IsDynamic || string.IsNullOrEmpty(asm.Location)) continue;
                var name = asm.GetName().Name ?? string.Empty;
                if ((more.Contains(name) || ScriptReferences.IsBasic(name, asm.Location, windows)) && seenReferences.Add(name))
                    parameters.ReferencedAssemblies.Add(asm.Location);
            }
            catch { }
        }
        using var provider = new CSharpCodeProvider();
        return provider.CompileAssemblyFromSource(parameters, source);
    }

    /// <summary>Loaded script assemblies stay locked until Revit closes; delete the rest.</summary>
    private static void CleanOldBinaries()
    {
        try
        {
            foreach (var file in Directory.GetFiles(BinFolder))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddHours(-1)) File.Delete(file);
                }
                catch { /* still loaded */ }
            }
        }
        catch { }
    }
}
#endif
