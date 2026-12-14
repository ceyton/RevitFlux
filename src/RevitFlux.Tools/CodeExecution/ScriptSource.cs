using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using Autodesk.Revit.DB;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Security;

namespace RevitFlux.Tools.CodeExecution;

/// <summary>
/// Builds the compilable source of a script and turns its outcome into a result. Shared by the
/// CodeDom (Revit 2023/2024) and Roslyn (2025+) executors.
/// </summary>
public static class ScriptSource
{
    public const string ScriptFile = "rf_script.cs";
    public const string MembersFile = "rf_members.cs";
    public const string TypeName = "RevitFlux.DynamicScript.ScriptRunner";

    /// <summary>
    /// The script body becomes Run(); <paramref name="members"/> (methods, fields, nested
    /// classes) go in the same class, so helpers can use the globals directly. #line directives
    /// make compile errors and stack traces point at the caller's own line numbers.
    /// </summary>
    public static string Wrap(string code, string? members)
    {
        var sb = new StringBuilder();
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Linq;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using Autodesk.Revit.DB;");
        sb.AppendLine("using Autodesk.Revit.UI;");
        sb.AppendLine("using Newtonsoft.Json.Linq;");
        sb.AppendLine("namespace RevitFlux.DynamicScript {");
        sb.AppendLine("public class ScriptRunner {");
        sb.AppendLine("public Autodesk.Revit.DB.Document document;");
        sb.AppendLine("public Autodesk.Revit.UI.UIDocument uiDocument;");
        sb.AppendLine("public Autodesk.Revit.ApplicationServices.Application app;");
        sb.AppendLine("public RevitFlux.Tools.Utilities.TransactionFailureHandling.FailureCapture failures;");
        sb.AppendLine("public RevitFlux.Tools.CodeExecution.ScriptFiles files;");
        sb.AppendLine("public Newtonsoft.Json.Linq.JObject args;");
        sb.AppendLine("public RevitFlux.Tools.CodeExecution.ScriptScopes " + ScriptRewriter.TrackerName + ";");
        sb.AppendLine("public object Run() {");
        sb.AppendLine("#line 1 \"" + ScriptFile + "\"");
        sb.AppendLine(ScriptRewriter.TrackScopes(code));
        sb.AppendLine("#line default");
        sb.AppendLine("return null; }");
        if (!string.IsNullOrWhiteSpace(members))
        {
            sb.AppendLine("#line 1 \"" + MembersFile + "\"");
            sb.AppendLine(ScriptRewriter.TrackScopes(members!));
            sb.AppendLine("#line default");
        }
        sb.AppendLine("}");
        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>"Line 4" for the script body, "members line 2" for the members section.</summary>
    public static string Where(string? file, int line) =>
        file != null && file.EndsWith(MembersFile, StringComparison.OrdinalIgnoreCase)
            ? "members line " + line
            : "Line " + line;

    /// <summary>Creates the runner instance and fills the globals.</summary>
    public static Func<object?> Bind(Assembly assembly, ScriptGlobals globals, ScriptScopes scopes)
    {
        var type = assembly.GetType(TypeName)!;
        var runner = Activator.CreateInstance(type)!;
        void Set(string name, object? value) => type.GetField(name)!.SetValue(runner, value);
        Set("document", globals.document);
        Set("uiDocument", globals.uiDocument);
        Set("app", globals.app);
        Set("failures", globals.failures);
        Set("files", globals.files);
        Set("args", globals.args);
        Set(ScriptRewriter.TrackerName, scopes);
        var run = type.GetMethod("Run")!;
        return () => run.Invoke(runner, null);
    }

    /// <summary>Runs the bound script under the transaction mode and builds the result.</summary>
    public static CortexResult<object> Execute(Func<object?> script, ScriptGlobals globals,
        Core.Tools.ScriptTransactionMode mode, ScriptScopes scopes)
    {
        object? result;
        CortexResult<object>? failure;
        try
        {
            failure = ScriptTransactionRunner.Run(globals.document, mode, script, scopes, out result,
                globals.opensOwnTransaction);
        }
        catch (Exception ex)
        {
            var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
            return RuntimeFailure(inner, mode, scopes, globals.failures);
        }
        if (failure != null) return failure;

        var data = Serialize(result);
        if (scopes.Closed.Count > 0)
            data["warning"] = "Script left scopes open; closed them: " + string.Join("; ", scopes.Closed);
        return CortexResult<object>.Ok(data);
    }

    private static CortexResult<object> RuntimeFailure(Exception ex, Core.Tools.ScriptTransactionMode mode,
        ScriptScopes scopes, Utilities.TransactionFailureHandling.FailureCapture? failures)
    {
        var sb = new StringBuilder();
        sb.Append(ex.GetType().Name);
        var at = ScriptLine(ex);
        if (at != null) sb.Append(" at ").Append(at);
        sb.Append(": ").Append(ex.Message);
        if (at == null)
        {
            // No line info: show the top frames instead of the whole trace.
            var frames = (ex.StackTrace ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(3);
            sb.Append(" | ").Append(string.Join(" | ", frames));
        }
        if (failures != null && failures.Errors.Count > 0)
            sb.Append(" | Revit errors: ").Append(Utilities.TransactionFailureHandling.Describe(failures));
        if (scopes.Closed.Count > 0)
            sb.Append(" | Closed open scopes: ").Append(string.Join("; ", scopes.Closed));

        return CortexResult<object>.Fail(CortexErrorCode.Unknown, "Runtime error: " + sb,
            suggestion: Suggest(ex.Message, mode));
    }

    /// <summary>Names the transactionMode that fits a transaction-state error.</summary>
    public static string Suggest(string message, Core.Tools.ScriptTransactionMode mode)
    {
        var m = message ?? "";
        if (m.IndexOf("Starting a new transaction is not permitted", StringComparison.OrdinalIgnoreCase) >= 0
            || m.IndexOf("transaction is already", StringComparison.OrdinalIgnoreCase) >= 0
            || (m.IndexOf("transaction group", StringComparison.OrdinalIgnoreCase) >= 0 && mode != Core.Tools.ScriptTransactionMode.Manual))
            return "A transaction was already open (mode " + mode.ToString().ToLowerInvariant() +
                   "). Either remove your own Transaction and use transactionMode auto, or keep it and use manual (edit scopes) or group.";
        if (m.IndexOf("outside of transaction", StringComparison.OrdinalIgnoreCase) >= 0
            || m.IndexOf("no open transaction", StringComparison.OrdinalIgnoreCase) >= 0
            || m.IndexOf("Modification of the document is forbidden", StringComparison.OrdinalIgnoreCase) >= 0)
            return "The model was changed with no transaction open (mode " + mode.ToString().ToLowerInvariant() +
                   "). Use transactionMode auto, or open your own Transaction in manual/group mode.";
        if (m.IndexOf("Object reference", StringComparison.OrdinalIgnoreCase) >= 0)
            return "A value on the reported line was null: check GetElement results, parameters and casts.";
        return "Fix the reported line. Open transactions and edit scopes were closed for you; do not call Cancel yourself after a failed Commit.";
    }

    /// <summary>"Line N" of the deepest script frame, or null when there is no line info.</summary>
    public static string? ScriptLine(Exception ex)
    {
        try
        {
            foreach (var frame in new StackTrace(ex, true).GetFrames() ?? new StackFrame[0])
            {
                var file = frame.GetFileName();
                if (file == null || frame.GetFileLineNumber() <= 0) continue;
                if (file.EndsWith(ScriptFile, StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(MembersFile, StringComparison.OrdinalIgnoreCase))
                    return Where(file, frame.GetFileLineNumber());
            }
        }
        catch { }
        return null;
    }

    public static JObject Serialize(object? result)
    {
        if (result == null) return new JObject { ["result"] = null };
        if (result is string || result is int || result is long || result is double || result is float
            || result is bool || result is decimal)
            return new JObject { ["result"] = JToken.FromObject(result) };
        if (result is Element elem)
            return new JObject
            {
                ["elementId"] = Utilities.ToolHelpers.GetElementIdValue(elem.Id),
                ["name"] = elem.Name,
                ["category"] = elem.Category?.Name
            };
        try
        {
            var json = JsonConvert.SerializeObject(result, new JsonSerializerSettings
            {
                ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
                MaxDepth = 5,
                Error = (sender, args) => args.ErrorContext.Handled = true
            });
            var token = JToken.Parse(json);
            // The result envelope expects a JObject; wrap a returned collection.
            return token as JObject ?? new JObject { ["result"] = token };
        }
        catch
        {
            return new JObject { ["result"] = result.ToString() };
        }
    }
}
