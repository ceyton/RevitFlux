using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Security;
using RevitFlux.Core.Session;
using RevitFlux.Plugin;
using RevitFlux.Plugin.Communication;
using RevitFlux.Server.Connection;
using Xunit;

namespace RevitFlux.Tests.Communication;

/// <summary>Named pipe transport, instance files and the server's choice of Revit.</summary>
public class PipeTransportTests
{
    private static int GetFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static string TempFolder() =>
        Path.Combine(Path.GetTempPath(), "rf-pipe-" + Guid.NewGuid().ToString("N"));

    private static SocketService NewService(int port, string folder, string? pipe = null) =>
        new(new CortexRouter(new CortexSession(new SessionStore()), new Router.FakeAnalyzer()), port,
            Path.Combine(folder, "session.key"), Path.Combine(folder, "instances"), "2026",
            pipe ?? "RevitFlux.test." + Guid.NewGuid().ToString("N"));

    private static int Pid => System.Diagnostics.Process.GetCurrentProcess().Id;

    [Fact]
    public async Task Pipe_ServesJsonRpcLines_AndChecksTheKey()
    {
        var folder = TempFolder();
        var service = NewService(GetFreePort(), folder);
        service.Start();
        try
        {
            using var pipe = new NamedPipeClientStream(".", service.PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(3000);
            // Not disposed: they leave the pipe open, and a flush after Stop() would throw.
            var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
            var reader =new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);

            await writer.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":\"1\",\"method\":\"say_hello\",\"params\":{},\"key\":\"wrong\"}");
            var rejected = JObject.Parse((await reader.ReadLineAsync())!);
            Assert.Equal(SocketService.KeyRejected, rejected["error"]!["code"]!.Value<int>());

            // Same connection, next line: framing survives a rejected request.
            await writer.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":\"2\",\"method\":\"say_hello\",\"params\":{},\"key\":\"" + service.Key + "\"}");
            var ok = JObject.Parse((await reader.ReadLineAsync())!);
            Assert.Equal("2", ok["id"]!.ToString());
            Assert.NotEqual(SocketService.KeyRejected, ok["error"]?["code"]?.Value<int>());

            service.Stop();
            var next = reader.ReadLineAsync();
            Assert.True(await Task.WhenAny(next, Task.Delay(3000)) == next, "Stop() left the pipe client open");
        }
        finally
        {
            service.Stop();
        }
    }

    [Fact]
    public void InstanceFile_IsWrittenOnStart_FollowsTheTitle_AndIsRemovedOnStop()
    {
        var folder = TempFolder();
        var port = GetFreePort();
        var service = NewService(port, folder);
        service.DocumentTitle = "Project1";
        service.Start();
        var file = InstanceFile.PathFor(Path.Combine(folder, "instances"), Pid);
        try
        {
            var info = JsonConvert.DeserializeObject<InstanceInfo>(File.ReadAllText(file))!;
            Assert.Equal(Pid, info.Pid);
            Assert.Equal(service.PipeName, info.Pipe);
            Assert.Equal(service.Key, info.Key);
            Assert.Equal(port, info.Port);
            Assert.Equal("2026", info.Version);
            Assert.Equal("Project1", info.Title);
            Assert.Equal(service.Key, File.ReadAllText(Path.Combine(folder, "session.key")));

            service.DocumentTitle = "Project2";
            Assert.Equal("Project2", JObject.Parse(File.ReadAllText(file))["title"]!.ToString());

            // The server reads what the plugin writes.
            var seen = RevitInstances.List(Path.Combine(folder, "instances"), _ => true);
            Assert.Equal(service.PipeName, Assert.Single(seen).Pipe);
        }
        finally
        {
            service.Stop();
        }
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task PortHeldByAnotherRevit_ServesOnThePipeOnly_AndKeepsTheirKey()
    {
        var folder = TempFolder();
        var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        var port = ((IPEndPoint)holder.LocalEndpoint).Port;
        var service = NewService(port, folder);
        try
        {
            service.Start();
            Assert.True(service.IsRunning);
            Assert.Null(service.TcpPort);
            Assert.False(File.Exists(Path.Combine(folder, "session.key")));
            var info = JObject.Parse(File.ReadAllText(InstanceFile.PathFor(Path.Combine(folder, "instances"), Pid)));
            Assert.Null(info["port"]);

            var revit = new RevitConnectionManager(port, Path.Combine(folder, "instances")) { IsAlive = _ => true };
            var reply = await revit.ExecuteAsync("say_hello", new JObject(), 10);
            Assert.NotEqual("RevitNotConnected", reply["error"]?["code"]?.ToString());
            Assert.NotEqual("KeyRejected", reply["error"]?["code"]?.ToString());
        }
        finally
        {
            service.Stop();
            holder.Stop();
        }
    }

    [Fact]
    public void List_DropsDeadAndBrokenFiles()
    {
        var folder = TempFolder();
        Directory.CreateDirectory(folder);
        InstanceFile.Write(folder, new InstanceInfo { Pid = 11, Pipe = "RevitFlux.11", Key = "k", Version = "2024" });
        InstanceFile.Write(folder, new InstanceInfo { Pid = 22, Pipe = "RevitFlux.22", Key = "k", Version = "2026" });
        File.WriteAllText(Path.Combine(folder, "33.json"), "{ not json");
        File.WriteAllText(Path.Combine(folder, "44.json"), "{\"pid\":44}");

        var live = RevitInstances.List(folder, pid => pid != 22);

        Assert.Equal(new[] { 11 }, live.Select(i => i.Pid));
        Assert.False(File.Exists(InstanceFile.PathFor(folder, 22)));
        Assert.Empty(RevitInstances.List(Path.Combine(folder, "missing"), _ => true));
    }

    private static RevitInstance I(int pid) => new(pid, "2026", "P" + pid, "RevitFlux." + pid, null, "k");

    [Fact]
    public void Pick_ChosenThenOnlyThenFrontWindow()
    {
        var a = I(1);
        var b = I(2);
        Assert.Null(RevitInstances.Pick(new List<RevitInstance>(), null, new[] { 1 }));
        Assert.Same(a, RevitInstances.Pick(new[] { a }, null, Array.Empty<int>()));
        Assert.Same(b, RevitInstances.Pick(new[] { a, b }, 2, new[] { 1 }));
        // Chosen Revit closed: fall back to the window order.
        Assert.Same(a, RevitInstances.Pick(new[] { a, b }, 9, new[] { 7, 1, 2 }));
        Assert.Same(b, RevitInstances.Pick(new[] { a, b }, null, new[] { 7, 2, 1 }));
        Assert.Null(RevitInstances.Pick(new[] { a, b }, null, new[] { 7 }));
    }

    [Fact]
    public async Task SeveralRevits_WithoutAWindow_AskToChoose_ThenStickToTheChoice()
    {
        var folder = TempFolder();
        var instances = Path.Combine(folder, "instances");
        var service = NewService(GetFreePort(), folder);
        service.Start();
        try
        {
            InstanceFile.Write(instances, new InstanceInfo { Pid = 999999, Pipe = "RevitFlux.none." + Guid.NewGuid().ToString("N"), Key = "k", Version = "2024", Title = "Other" });
            var revit = new RevitConnectionManager(1, instances) { IsAlive = _ => true, WindowOrder = Array.Empty<int> };

            var ask = await revit.ExecuteAsync("say_hello", new JObject(), 10);
            Assert.Equal("SeveralRevits", ask["error"]!["code"]!.ToString());
            Assert.Contains("999999", ask["error"]!["suggestion"]!.ToString());

            var list = revit.ListInstances();
            Assert.Equal(2, list["count"]!.Value<int>());

            Assert.Equal("UnknownInstance", revit.Use(5)["error"]!["code"]!.ToString());
            revit.Use(Pid);
            var reply = await revit.ExecuteAsync("say_hello", new JObject(), 10);
            Assert.NotEqual("RevitNotConnected", reply["error"]?["code"]?.ToString());
            Assert.NotEqual("SeveralRevits", reply["error"]?["code"]?.ToString());
            Assert.True(revit.ListInstances()["instances"]!.Single(r => r["pid"]!.Value<int>() == Pid)["current"]!.Value<bool>());
        }
        finally
        {
            service.Stop();
        }
    }

    [Fact]
    public async Task AutomaticPick_IsAnnouncedOnce_AndSticks()
    {
        var folder = TempFolder();
        var instances = Path.Combine(folder, "instances");
        var service = NewService(GetFreePort(), folder);
        service.Start();
        try
        {
            InstanceFile.Write(instances, new InstanceInfo { Pid = 999999, Pipe = "RevitFlux.none." + Guid.NewGuid().ToString("N"), Key = "k", Version = "2024" });
            var order = new[] { Pid, 999999 };
            var revit = new RevitConnectionManager(1, instances) { IsAlive = _ => true, WindowOrder = () => order };

            var first = await revit.ExecuteAsync("say_hello", new JObject(), 10);
            Assert.Contains($"pid {Pid}", first["_revit"]?.ToString());

            // The other Revit comes to the front: calls stay with the first pick, no second note.
            order = new[] { 999999, Pid };
            var second = await revit.ExecuteAsync("say_hello", new JObject(), 10);
            Assert.Null(second["_revit"]);
            Assert.NotEqual("RevitNotConnected", second["error"]?["code"]?.ToString());
        }
        finally
        {
            service.Stop();
        }
    }

    [Fact]
    public async Task PipeUnreachable_FallsBackToTheInstancePort()
    {
        var folder = TempFolder();
        var port = GetFreePort();
        var service = NewService(port, folder);
        service.Start();
        try
        {
            var instances = Path.Combine(folder, "other");
            InstanceFile.Write(instances, new InstanceInfo { Pid = 4242, Pipe = "RevitFlux.none." + Guid.NewGuid().ToString("N"), Port = port, Key = service.Key!, Version = "2026" });
            var revit = new RevitConnectionManager(1, instances) { IsAlive = _ => true };

            var reply = await revit.ExecuteAsync("say_hello", new JObject(), 10);
            Assert.NotEqual("RevitNotConnected", reply["error"]?["code"]?.ToString());
            Assert.NotEqual("KeyRejected", reply["error"]?["code"]?.ToString());
        }
        finally
        {
            service.Stop();
        }
    }

    [Fact]
    public async Task ServerLine_IsBounded_ExtraCallsAreRefusedAtOnce()
    {
        // Host test 2026-12-17: the server sends one call at a time and kept the rest in an
        // unbounded line, so the add-in's own limit was never reached from one session.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var revit = new RevitConnectionManager(port, TempFolder()) { MaxWaiting = 2 };
            var held = revit.ExecuteAsync("slow", new JObject(), 1);   // sent, never answered
            await Task.Delay(200);
            var waiting = new[] { revit.ExecuteAsync("a", new JObject(), 1), revit.ExecuteAsync("b", new JObject(), 1) };
            await Task.Delay(100);
            var started = DateTime.UtcNow;
            var refused = await revit.ExecuteAsync("c", new JObject(), 3);
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1));
            Assert.Equal("Busy", refused["error"]!["code"]!.ToString());
            Assert.Contains("did NOT run", refused["error"]!["message"]!.ToString());
            await Task.WhenAll(waiting.Append(held));
            // Once the line has emptied, calls are taken again.
            var later = await revit.ExecuteAsync("d", new JObject(), 1);
            Assert.NotEqual("Busy", later["error"]?["code"]?.ToString());
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task NoInstances_UsesTcpAsBefore()
    {
        var revit = new RevitConnectionManager(1, TempFolder());
        var reply = await revit.ExecuteAsync("say_hello", new JObject(), 5);
        Assert.Equal("RevitNotConnected", reply["error"]!["code"]!.ToString());
        Assert.Contains("127.0.0.1:1", reply["error"]!["message"]!.ToString());
    }
}
