#if REVIT2025_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Autodesk.Revit.DB;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.Utilities;

namespace RevitFlux.Tools.CodeExecution;

/// <summary>
/// Compiles and executes C# code snippets inside the Revit process. Requires Revit 2025+ (net8).
///
/// Roslyn isolation: Revit hosts every add-in in ONE shared AssemblyLoadContext, and sibling
/// add-ins ship older System.Collections.Immutable / System.Reflection.Metadata copies. Simple-name
/// binding in the default ALC then hands Microsoft.CodeAnalysis 4.12 the wrong (older) dependency,
/// failing with "Could not load Microsoft.CodeAnalysis 4.12.0.0". To avoid this, the COMPILATION
/// step (the only Roslyn-touching code) is delegated to <see cref="RoslynCompilerWorker"/> loaded
/// into a dedicated <see cref="RoslynLoadContext"/> that resolves Roslyn + its 8.0 deps from OUR
/// plugin folder. This type itself references NO Microsoft.CodeAnalysis types, so the default ALC
/// never loads Roslyn (which would re-introduce the race). The emitted assembly bytes are then
/// loaded and run here in the default ALC, where the script's Revit API types match the live globals.
/// </summary>
public static class RoslynExecutor
{
    private static MethodInfo? _compileMethod;
    private static readonly object _compileLock = new object();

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
            var referencePaths = GatherReferencePaths();

            // Compile inside the isolated ALC (Roslyn + 8.0 deps resolved from our folder).
            byte[]? assemblyBytes;
            byte[]? pdbBytes;
            string[] compileErrors;
            try
            {
                using var timed = Core.Metrics.Phase.Time("compile");
                var compile = GetCompileMethod();
                var args = new object?[] { wrappedCode, referencePaths.ToArray(), 0, null, null };
                assemblyBytes = (byte[]?)compile.Invoke(null, args);
                compileErrors = (string[])args[3]! ?? Array.Empty<string>();
                pdbBytes = args[4] as byte[];
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                return CortexResult<object>.Fail(
                    CortexErrorCode.Unknown,
                    $"Roslyn compilation failed: {ex.InnerException.Message}",
                    suggestion: "This is an internal compiler/assembly-loading error, not a problem with your code.");
            }

            if (assemblyBytes == null)
            {
                return CortexResult<object>.Fail(
                    CortexErrorCode.InvalidInput,
                    $"Compilation error:\n{string.Join("\n", compileErrors)}",
                    suggestion: "Globals: document, uiDocument, app, failures, files. Use explicit 'return'.");
            }

            // Load + run the emitted assembly in the DEFAULT ALC so the script's Revit API
            // types are identical to the live document/globals. The pdb gives line numbers.
            assembly = pdbBytes != null ? Assembly.Load(assemblyBytes, pdbBytes) : Assembly.Load(assemblyBytes);
        }
        catch (Exception ex)
        {
            return CortexResult<object>.Fail(CortexErrorCode.Unknown, $"Compilation failed: {ex.Message}");
        }

        var scopes = new ScriptScopes();
        return ScriptSource.Execute(ScriptSource.Bind(assembly, globals, scopes), globals, transactionMode, scopes,
            code, members);
    }

    /// <summary>
    /// Lazily creates the isolated Roslyn ALC, loads RevitFlux.Tools into it, and caches the
    /// <see cref="RoslynCompilerWorker.Compile"/> MethodInfo. Invoking it runs the Roslyn
    /// compilation inside that context, where Microsoft.CodeAnalysis + Immutable/Metadata 8.0
    /// bind to our plugin-folder copies instead of a sibling add-in's older versions.
    /// </summary>
    private static MethodInfo GetCompileMethod()
    {
        if (_compileMethod != null)
            return _compileMethod;

        lock (_compileLock)
        {
            if (_compileMethod != null)
                return _compileMethod;

            var dir = Path.GetDirectoryName(typeof(RoslynExecutor).Assembly.Location);
            if (string.IsNullOrEmpty(dir))
                dir = AppContext.BaseDirectory;

            var alc = new RoslynLoadContext(dir!);
            var toolsAsm = alc.LoadFromAssemblyPath(Path.Combine(dir!, "RevitFlux.Tools.dll"));
            var workerType = toolsAsm.GetType("RevitFlux.Tools.CodeExecution.RoslynCompilerWorker", throwOnError: true)!;
            _compileMethod = workerType.GetMethod("Compile", BindingFlags.Public | BindingFlags.Static)
                ?? throw new InvalidOperationException("RoslynCompilerWorker.Compile not found");
            return _compileMethod;
        }
    }

    /// <summary>
    /// AssemblyLoadContext that serves Roslyn (Microsoft.CodeAnalysis*) and its 8.0 dependencies
    /// (System.Collections.Immutable / System.Reflection.Metadata) plus RevitFlux.Tools from the
    /// plugin folder, and defers everything else (Revit API, RevitFlux.Core, the .NET runtime) to
    /// the default ALC so those types stay shared.
    /// </summary>
    private sealed class RoslynLoadContext : AssemblyLoadContext
    {
        private readonly string _dir;

        public RoslynLoadContext(string dir) : base(name: "RevitFluxRoslyn", isCollectible: false)
        {
            _dir = dir;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var name = assemblyName.Name;
            if (string.IsNullOrEmpty(name))
                return null;

            bool isolate = name!.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)
                || name == "System.Collections.Immutable"
                || name == "System.Reflection.Metadata"
                || name == "RevitFlux.Tools";

            if (isolate)
            {
                var path = Path.Combine(_dir, name + ".dll");
                if (File.Exists(path))
                    return LoadFromAssemblyPath(path);
            }

            return null; // defer to the default ALC
        }
    }

    /// <summary>
    /// Collects the file paths of the assemblies the script may reference. Pure string work —
    /// deliberately does NOT touch Microsoft.CodeAnalysis (MetadataReference creation happens in
    /// the isolated worker), so JITing this type never loads Roslyn into the default ALC.
    /// </summary>
    private static List<string> GatherReferencePaths()
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddTrustedPlatformAssemblies(paths, seen);

        AddAssemblyPath(paths, seen, typeof(object).Assembly);
        AddAssemblyPath(paths, seen, typeof(Enumerable).Assembly);
        AddAssemblyPath(paths, seen, typeof(List<>).Assembly);
        AddAssemblyPath(paths, seen, typeof(Document).Assembly);
        AddAssemblyPath(paths, seen, typeof(Autodesk.Revit.UI.UIDocument).Assembly);
        AddAssemblyPath(paths, seen, typeof(JObject).Assembly);

        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (ShouldReferenceLoadedAssembly(asm))
                AddAssemblyPath(paths, seen, asm);
        }

        return paths;
    }

    private static void AddTrustedPlatformAssemblies(List<string> paths, HashSet<string> seen)
    {
        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (string.IsNullOrEmpty(tpa))
            return;

        foreach (var path in tpa!.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;

            var name = Path.GetFileNameWithoutExtension(path);
            if (!IsFrameworkReference(name))
                continue;

            AddPath(paths, seen, path);
        }
    }

    private static bool IsFrameworkReference(string name)
    {
        return name == "netstandard"
            || name == "Microsoft.CSharp"
            || name == "WindowsBase"
            || name == "PresentationCore"
            || name == "PresentationFramework"
            || name.StartsWith("System.", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldReferenceLoadedAssembly(Assembly asm)
    {
        try
        {
            if (asm.IsDynamic || string.IsNullOrEmpty(asm.Location))
                return false;

            var name = asm.GetName().Name ?? string.Empty;
            return name == "RevitAPI"
                || name == "RevitAPIUI"
                || name == "Newtonsoft.Json"
                || name.StartsWith("Autodesk.Revit.", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("RevitFlux.", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void AddAssemblyPath(List<string> paths, HashSet<string> seen, Assembly asm)
    {
        try
        {
            if (asm.IsDynamic || string.IsNullOrEmpty(asm.Location))
                return;

            AddPath(paths, seen, asm.Location);
        }
        catch { }
    }

    private static void AddPath(List<string> paths, HashSet<string> seen, string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return;

            var name = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrEmpty(name) || !seen.Add(name))
                return;

            paths.Add(path);
        }
        catch { }
    }
}
#endif
