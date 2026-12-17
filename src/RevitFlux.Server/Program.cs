using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using RevitFlux.Server.Connection;
using RevitFlux.Server.Tools;

var port = RevitConnectionManager.ResolvePort();

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Services.AddSingleton(new RevitConnectionManager(port, RevitInstances.DefaultFolder));
builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new()
        {
            Name = "RevitFlux",
            // From src/Directory.Build.props, without the commit suffix.
            Version = (System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(RevitConnectionManager).Assembly)?.InformationalVersion ?? "0.0.0").Split('+')[0]
        };
        options.ServerInstructions =
            "Core Revit tools are listed; use find_tools then run_tool for everything else. On a model, start with run_tool " +
            "project_brief (what is remembered and what changed); record the architect's rules with decisions. Query narrowly: filter by " +
            "category and limit counts. Lists come as tables: \"same\" holds values shared by every row. A _preview result is " +
            "incomplete. Use dryRun before destructive or bulk changes. send_code_to_revit is a LAST RESORT: only when no " +
            "dedicated tool fits, and after the user's explicit consent. " +
            "Calls that changed the model can become a reusable node graph with sliders (graph tool). " +
            "Failed calls are logged automatically; for a wrong result or missing tool, run_tool log_issue {tool, problem, expected}.";
    })
    .WithStdioServerTransport()
    .WithToolsFromAssembly()
    .WithRequestFilters(filters => filters.AddCallToolFilter(next => (request, ct) =>
        IssueLog.Watch(request, () =>
            // Checked before the SDK binds them: it ignores unknown names and hides type errors.
            request.MatchedPrimitive is McpServerTool tool
            && ArgumentCheck.Problems(tool.ProtocolTool, request.Params?.Arguments) is { } problems
                ? ValueTask.FromResult(ToolCatalog.Error(problems))
                : next(request, ct))))
    .WithRequestFilters(filters => filters.AddListToolsFilter(next => async (request, ct) =>
    {
        var result = await next(request, ct);
        result.Tools = result.Tools.Where(t => ToolCatalog.Core.Contains(t.Name)).ToList();
        return result;
    }));
await builder.Build().RunAsync();
