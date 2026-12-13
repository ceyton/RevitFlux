using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Session;
using RevitFlux.Plugin;
using RevitFlux.Plugin.Communication;
using Xunit;

namespace RevitFlux.Tests.Communication;

/// <summary>
/// Real-TCP tests for the SocketService lifecycle. Audit 2026-06-11: Stop() only
/// stopped the listener — connections accepted earlier kept serving requests,
/// bypassing the OnDocumentClosing protection ("prevent stale commands reaching
/// a different document") entirely.
/// </summary>
public class SocketServiceStopTests
{
    private static int GetFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    [Fact]
    public async Task Stop_ClosesActiveClientConnections()
    {
        var session = new CortexSession(new SessionStore());
        var router = new CortexRouter(session, new Router.FakeAnalyzer());
        var port = GetFreePort();
        var service = new SocketService(router, port);
        service.Start();
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            using var stream = client.GetStream();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            using var reader = new StreamReader(stream, Encoding.UTF8);

            // Prove the per-client loop is alive: any JSON-RPC line gets a response
            // (an error response for an unknown tool is fine).
            await writer.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"say_hello\",\"params\":{},\"key\":\"" + service.Key + "\"}");
            var first = await reader.ReadLineAsync();
            Assert.NotNull(first);

            service.Stop();

            // After Stop the server must close the connection: the next read completes
            // quickly with EOF (null) or a reset, instead of blocking on a live socket.
            var readTask = reader.ReadLineAsync();
            var winner = await Task.WhenAny(readTask, Task.Delay(3000));
            Assert.True(winner == readTask,
                "Stop() left the client connection open: the read did not complete");
            if (readTask.Status == TaskStatus.RanToCompletion)
                Assert.Null(readTask.Result);
        }
        finally
        {
            service.Stop();
        }
    }

    [Fact]
    public async Task Requests_WithoutTheSessionKey_AreRejected()
    {
        var session = new CortexSession(new SessionStore());
        var router = new CortexRouter(session, new Router.FakeAnalyzer());
        var port = GetFreePort();
        var keyFile = Path.Combine(Path.GetTempPath(), "rf-sock-" + System.Guid.NewGuid().ToString("N"), "session.key");
        var service = new SocketService(router, port, keyFile);
        service.Start();
        try
        {
            Assert.Equal(service.Key, File.ReadAllText(keyFile));
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            using var stream = client.GetStream();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            using var reader = new StreamReader(stream, Encoding.UTF8);

            foreach (var key in new[] { "", ",\"key\":\"wrong\"" })
            {
                await writer.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":\"1\",\"method\":\"say_hello\",\"params\":{}" + key + "}");
                var reply = JObject.Parse((await reader.ReadLineAsync())!);
                Assert.Equal(SocketService.KeyRejected, reply["error"]!["code"]!.Value<int>());
            }

            await writer.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":\"2\",\"method\":\"say_hello\",\"params\":{},\"key\":\"" + service.Key + "\"}");
            var ok = JObject.Parse((await reader.ReadLineAsync())!);
            Assert.NotEqual(SocketService.KeyRejected, ok["error"]?["code"]?.Value<int>());
        }
        finally
        {
            service.Stop();
        }
    }
}
