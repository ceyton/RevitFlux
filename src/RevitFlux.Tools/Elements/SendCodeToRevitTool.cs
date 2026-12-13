using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Results;
using RevitFlux.Core.Security;
using RevitFlux.Core.Session;
using RevitFlux.Core.Tools;
using RevitFlux.Tools.CodeExecution;
using System;
using System.IO;
using System.Text.RegularExpressions;

namespace RevitFlux.Tools.Elements;

/// <summary>
/// Executes custom C# code snippets in the Revit context.
/// Uses Roslyn (net8) on Revit 2025+, CSharpCodeProvider (net48) on Revit 2023/2024.
/// HARD-GATED by CortexSettings.EnableCodeExecution — default false.
/// CortexRouter records every invocation in audit.jsonl with code snippet + SHA-256.
/// Scripts are persisted to ~/.revitflux/scripts/ and cleaned up at Revit shutdown
/// unless marked as reusable.
/// </summary>
[ToolSafety(false, true)]
public class SendCodeToRevitTool : ICortexTool, ICommandTimeoutTool
{
    public static readonly string ScriptsFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".revitflux", "scripts");

    public string Name => "send_code_to_revit";
    public string Category => "Code";
    // Includes the time the user takes to answer the confirmation dialog. Must stay below
    // the server-side 300 s timeout so the caller gets this layer's clearer error.
    public int CommandTimeoutSeconds => 280;
    public bool RequiresDocument => true;
    public bool IsDynamic => false;
    public string Description => "LAST RESORT: run C# in Revit when no dedicated tool fits, after the user's consent. Globals: document, uiDocument, app, failures (IFailuresPreprocessor for Commit), files (safe file IO). Open transactions and edit scopes are closed for you on return or error.";

    public CortexResult<object> Execute(JObject input, CortexSession session)
    {
        // Gate 1: settings flag must be explicitly enabled
        var settings = CortexSettings.Load();
        if (!settings.EnableCodeExecution)
        {
            return CortexResult<object>.Fail(
                CortexErrorCode.PermissionDenied,
                "send_code_to_revit is disabled in this installation. STOP: do NOT retry this tool. Ask the user to enable code execution via RevitFlux Settings > Safety (or \"EnableCodeExecution\": true in ~/.revitflux/settings.json), or solve the task with dedicated tools instead.",
                suggestion: "Do not retry send_code_to_revit. Either ask the user to enable it in Settings, or use native tools (ai_element_filter, export_elements_data, bulk_modify_parameter_values, etc.) for the same task.");
        }

        var doc = session.Store.Get<object>("activeDocument") as Document;
        if (doc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "No active document in session");

        var code = input["code"]?.Value<string>();
        var transactionMode = input["transactionMode"]?.Value<string>() ?? "auto";
        var reusable = input["reusable"]?.Value<bool>() ?? false;
        var scriptName = SanitizeName(input["scriptName"]?.Value<string>() ?? "script");
        var members = input["members"]?.Value<string>();

        if (string.IsNullOrEmpty(code))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput, "code is required");

        if (!ScriptTransactionModes.TryParse(transactionMode, out var mode))
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                $"Unknown transactionMode '{transactionMode}'",
                suggestion: "Use auto, manual, group or readonly.");

        // Gate 2: sandbox validation
        var sandboxResult = CodeSandbox.Validate(code!)
            ?? (string.IsNullOrWhiteSpace(members) ? null : CodeSandbox.Validate(members!));
        if (sandboxResult != null)
        {
            return sandboxResult;
        }
        var allCode = code + "\n" + members;
        mode = ScriptRewriter.ResolveAuto(mode, allCode, out var modeNote);

        // Gate 3: explicit user confirmation, unless the user turned it off in Settings.
        // A request whose caller already gave up must not run either way.
        if (settings.SkipScriptConfirmation)
        {
            if (session.IsExecutionAbandoned?.Invoke() == true)
                return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Script not run: the caller timed out");
        }
        else if (!session.RequestConfirmation("execute C# script", 1, critical: true))
            return CortexResult<object>.Fail(CortexErrorCode.Cancelled, "Script execution cancelled by user");

        // Persist script to ~/.revitflux/scripts/
        var scriptPath = PersistScript(string.IsNullOrWhiteSpace(members) ? code! : code + "\n// ---- members ----\n" + members,
            scriptName, reusable);

        // Build globals from session
        var uiApp = session.Store.Get<object>("uiApplication") as Autodesk.Revit.UI.UIApplication;
        var uiDoc = uiApp?.ActiveUIDocument;

        if (uiDoc == null)
            return CortexResult<object>.Fail(CortexErrorCode.InvalidInput,
                "UIApplication not available in session");

        var globals = new ScriptGlobals
        {
            document = doc,
            uiDocument = uiDoc,
            app = uiApp!.Application,
            files = new ScriptFiles(doc.PathName),
            opensOwnTransaction = ScriptRewriter.OpensOwnTransaction(allCode)
        };

        CortexResult<object> result;
#if REVIT2025_OR_GREATER
        result = RoslynExecutor.Execute(code!, globals, mode, members);
#else
        result = CodeDomExecutor.Execute(code!, globals, mode, members);
#endif
        if (modeNote != null && result.Success && result.Data is JObject withNote)
            withNote["transactionMode"] = modeNote;

        // TEMP scripts are deleted at Revit close, so their path is not worth the tokens.
        if (reusable && result.Success && result.Data is not null)
        {
            var data = result.Data as JObject ?? JObject.FromObject(result.Data);
            data["scriptSavedTo"] = scriptPath;
            return CortexResult<object>.Ok(data);
        }

        return result;
    }

    /// <summary>
    /// Saves the script to ~/.revitflux/scripts/ with a TEMP or REUSABLE header.
    /// Returns the full path of the saved file.
    /// </summary>
    private static string PersistScript(string code, string scriptName, bool reusable)
    {
        try
        {
            Directory.CreateDirectory(ScriptsFolder);
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var fileName = $"{stamp}_{scriptName}.cs";
            var filePath = Path.Combine(ScriptsFolder, fileName);

            var lifetime = reusable ? "REUSABLE" : "TEMP";
            var header =
                $"// {lifetime}\n" +
                $"// Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n" +
                $"// Name: {scriptName}\n" +
                "// =============================================\n";

            File.WriteAllText(filePath, header + code);
            return filePath;
        }
        catch
        {
            return "(could not save script)";
        }
    }

    /// <summary>Removes all TEMP scripts from ~/.revitflux/scripts/.</summary>
    public static void CleanupTempScripts()
    {
        if (!Directory.Exists(ScriptsFolder)) return;
        foreach (var file in Directory.GetFiles(ScriptsFolder, "*.cs"))
        {
            try
            {
                using var reader = new StreamReader(file);
                var firstLine = reader.ReadLine() ?? "";
                if (firstLine.TrimStart().StartsWith("// TEMP", StringComparison.OrdinalIgnoreCase))
                    File.Delete(file);
            }
            catch { }
        }
    }

    private static string SanitizeName(string name)
    {
        var safe = Regex.Replace(name, @"[^\w\-]", "-").Trim('-');
        return safe.Length == 0 ? "script" : safe.Substring(0, Math.Min(safe.Length, 40));
    }
}
