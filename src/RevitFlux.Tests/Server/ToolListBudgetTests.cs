using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using RevitFlux.Server.Connection;
using RevitFlux.Server.Tools;
using Xunit;
using Xunit.Abstractions;

namespace RevitFlux.Tests.Server;

/// <summary>
/// The listed tools are sent to the model in every session. This fails when they grow, so any
/// growth is a decision: shorten something else, or raise the budget on purpose.
/// </summary>
public class ToolListBudgetTests
{
    /// <summary>UTF-8 bytes of the listed tool definitions (about 4 bytes per token).</summary>
    private const int BudgetBytes = 25_000; // 24,175 on 2026-12-13

    private readonly ITestOutputHelper _output;
    public ToolListBudgetTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void ListedTools_StayWithinBudget()
    {
        var services = new ServiceCollection().AddSingleton(new RevitConnectionManager()).BuildServiceProvider();
        var options = new McpServerToolCreateOptions { Services = services };
        var tools = typeof(ToolCatalog).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name is { } n && ToolCatalog.Core.Contains(n))
            .Select(m => McpServerTool.Create(m, options: options).ProtocolTool)
            .ToList();
        Assert.Equal(ToolCatalog.Core.Count, tools.Count);

        var sizes = tools.ToDictionary(t => t.Name,
            t => Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(t, McpJsonUtilities.DefaultOptions)));
        foreach (var pair in sizes.OrderByDescending(p => p.Value))
            _output.WriteLine($"{pair.Value,6}  {pair.Key}");
        var total = sizes.Values.Sum();
        _output.WriteLine($"{total,6}  total (budget {BudgetBytes})");
        Assert.True(total <= BudgetBytes,
            $"Listed tools take {total} bytes, over the {BudgetBytes} budget. Shorten descriptions or move a tool behind find_tools.");
    }
}
