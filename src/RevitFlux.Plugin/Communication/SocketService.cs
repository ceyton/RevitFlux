using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Security;

namespace RevitFlux.Plugin.Communication;

/// <summary>
/// Serves JSON-RPC lines on a named pipe for this Revit process (RevitFlux.&lt;pid&gt;, current user
/// only) and on TCP 127.0.0.1 when the port is free. Several Revits can run side by side: the
/// first one gets the port, every one gets its pipe and an instance file the server reads.
/// </summary>
public class SocketService
{
    private TcpListener? _listener;
    private volatile bool _isRunning;
    private volatile bool _tcpListening;
    private Thread? _listenerThread;
    private Thread? _pipeThread;
    private CancellationTokenSource? _pipeStop;
    private readonly CortexRouter _router;
    private readonly int _port;
    private readonly ConcurrentDictionary<IDisposable, byte> _activeClients = new();
    private readonly string _keyFile;
    private readonly string? _instanceFolder;
    private readonly string _version;
    private readonly int _pid;
    private volatile string? _key;
    private string _title = "";
    private DateTime _started;

    public bool IsRunning => _isRunning;

    /// <summary>The TCP port while it is ours; null when another Revit holds it (pipe only).</summary>
    public int? TcpPort => _isRunning && _tcpListening ? _port : null;

    public string PipeName { get; }

    /// <param name="keyFile">Where the TCP session key is written; defaults to ~/.revitflux/session.key.</param>
    /// <param name="instanceFolder">Where this instance announces itself to the server; null writes no file.</param>
    public SocketService(CortexRouter router, int port = 8090, string? keyFile = null,
        string? instanceFolder = null, string version = "", string? pipeName = null)
    {
        _router = router;
        _port = port;
        _keyFile = keyFile ?? SessionKey.DefaultPath;
        _instanceFolder = instanceFolder;
        _version = version;
        using (var self = System.Diagnostics.Process.GetCurrentProcess()) _pid = self.Id;
        PipeName = pipeName ?? InstanceFile.PipeName(_pid);
    }

    /// <summary>The key requests must carry while the service runs.</summary>
    public string? Key => _key;

    /// <summary>Title of the model in use, shown to the server when several Revits run.</summary>
    public string DocumentTitle
    {
        get => _title;
        set
        {
            if (_title == (value ?? "")) return;
            _title = value ?? "";
            if (_isRunning) WriteInstanceFile();
        }
    }

    public void Start()
    {
        if (_isRunning) return;
        _key = SessionKey.New();
        _tcpListening = StartTcp();
        // The key file is written only once the port is ours: a second Revit that failed to bind
        // must not replace the key of the one that is listening.
        if (_tcpListening)
        {
            try { SessionKey.Write(_keyFile, _key); }
            catch
            {
                StopTcp();
                throw;
            }
        }

        _pipeStop = new CancellationTokenSource();
        _isRunning = true;
        _started = DateTime.UtcNow;
        _pipeThread = new Thread(ListenOnPipe) { IsBackground = true };
        _pipeThread.Start(_pipeStop.Token);
        if (_tcpListening)
        {
            _listenerThread = new Thread(ListenForClients) { IsBackground = true };
            _listenerThread.Start();
        }
        WriteInstanceFile();
    }

    private bool StartTcp()
    {
        // A listener left over from a crashed accept loop still holds the port.
        try { _listener?.Stop(); } catch { }
        _listener = new TcpListener(IPAddress.Loopback, _port);
        // The port can stay busy for a moment after Stop() while sockets close.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                _listener.Start();
                return true;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse && attempt < 5)
            {
                Thread.Sleep(200);
            }
            catch (SocketException ex)
            {
                // Another Revit holds the port: serve on the pipe only.
                System.Diagnostics.Trace.WriteLine($"[RevitFlux] Port {_port} not available ({ex.SocketErrorCode}); pipe only");
                _listener = null;
                return false;
            }
        }
    }

    private void StopTcp()
    {
        _tcpListening = false;
        try { _listener?.Stop(); } catch { }
    }

    private void WriteInstanceFile()
    {
        if (_instanceFolder == null || _key == null) return;
        try
        {
            InstanceFile.Write(_instanceFolder, new InstanceInfo
            {
                Pid = _pid,
                Version = _version,
                Title = _title,
                Pipe = PipeName,
                Port = _tcpListening ? _port : null,
                Key = _key,
                Started = _started
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[RevitFlux] Could not write the instance file: {ex.Message}");
        }
    }

    public void Stop()
    {
        _isRunning = false;
        StopTcp();
        try { _pipeStop?.Cancel(); } catch (ObjectDisposedException) { }
        if (_instanceFolder != null) InstanceFile.Remove(_instanceFolder, _pid);

        // Close the active client connections too: a connection accepted before
        // Stop() would otherwise keep serving requests — e.g. stale commands
        // reaching a document that OnDocumentClosing is tearing down.
        foreach (var client in _activeClients.Keys)
        {
            try
            {
                if (client is TcpClient tcp) tcp.Client.LingerState = new LingerOption(true, 0);
                client.Dispose();
            }
            catch { /* already gone */ }
        }
        _activeClients.Clear();
    }

    private void ListenForClients()
    {
        var failures = 0;
        while (_isRunning && _tcpListening)
        {
            try
            {
                var client = _listener!.AcceptTcpClient();
                failures = 0;
                var thread = new Thread(HandleClient) { IsBackground = true };
                thread.Start(client);
            }
            catch (Exception) when (!_isRunning || !_tcpListening)
            {
                // Normal shutdown via Stop() — exit cleanly.
                break;
            }
            catch (SocketException ex) when (++failures < 20)
            {
                // A client that gave up (timeout, cancel) can reset its connection before it is
                // accepted. That is not a listener failure: keep accepting.
                System.Diagnostics.Trace.WriteLine($"[RevitFlux] Accept failed ({ex.SocketErrorCode}); continuing");
                Thread.Sleep(50);
            }
            catch (Exception ex)
            {
                // Real listener failure: release the port; the pipe keeps serving.
                StopTcp();
                WriteInstanceFile();
                System.Diagnostics.Trace.WriteLine(
                    $"[RevitFlux] Listener crashed unexpectedly: {ex.Message}");
                break;
            }
        }
    }

    private void ListenOnPipe(object? state)
    {
        var stop = (CancellationToken)state!;
        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe(PipeName);
                pipe.WaitForConnectionAsync(stop).GetAwaiter().GetResult();
                failures = 0;
                var thread = new Thread(HandleClient) { IsBackground = true };
                thread.Start(pipe);
            }
            catch (Exception) when (stop.IsCancellationRequested)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception ex) when (++failures < 20)
            {
                pipe?.Dispose();
                System.Diagnostics.Trace.WriteLine($"[RevitFlux] Pipe accept failed ({ex.Message}); continuing");
                Thread.Sleep(50);
            }
            catch (Exception ex)
            {
                pipe?.Dispose();
                System.Diagnostics.Trace.WriteLine($"[RevitFlux] Pipe listener stopped: {ex.Message}");
                break;
            }
        }
    }

    /// <summary>A pipe only the current Windows user can open.</summary>
    internal static NamedPipeServerStream CreatePipe(string name)
    {
        // Tests run the net48 build on .NET 8, which has no PipeSecurity constructor; there
        // PipeOptions.CurrentUserOnly (not in net48's enum) gives the same owner-only ACL.
        if (Environment.Version.Major < 5) return CreatePipeWithAcl(name);
        const PipeOptions currentUserOnly = (PipeOptions)0x20000000;
        return new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | currentUserOnly);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NamedPipeServerStream CreatePipeWithAcl(string name)
    {
#if NETFRAMEWORK
        var security = new PipeSecurity();
        using (var me = WindowsIdentity.GetCurrent())
            security.AddAccessRule(new PipeAccessRule(me.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
#else
        throw new PlatformNotSupportedException();
#endif
    }

    private void HandleClient(object? state)
    {
        var client = (IDisposable)state!;
        _activeClients.TryAdd(client, 0);
        // Covers the accept-vs-Stop race: a client registered after Stop()'s
        // sweep must not survive it.
        if (!_isRunning)
        {
            _activeClients.TryRemove(client, out _);
            client.Dispose();
            return;
        }
        try
        {
            Stream stream = client is TcpClient tcp ? tcp.GetStream() : (Stream)client;
            using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };

            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                var response = ProcessRequest(line);
                writer.WriteLine(response);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[RevitFlux] Client error: {ex.Message}");
        }
        finally
        {
            _activeClients.TryRemove(client, out _);
            try { client.Dispose(); } catch { }
        }
    }

    /// <summary>JSON-RPC error code for a request without the right session key.</summary>
    public const int KeyRejected = -32001;

    private string ProcessRequest(string requestJson)
    {
        JsonRpcRequest? request;
        try
        {
            request = JsonConvert.DeserializeObject<JsonRpcRequest>(requestJson);
        }
        catch
        {
            return JsonConvert.SerializeObject(
                JsonRpcResponse.Fail(null, -32700, "Parse error"));
        }

        if (request == null || string.IsNullOrEmpty(request.Method))
        {
            return JsonConvert.SerializeObject(
                JsonRpcResponse.Fail(request?.Id, -32600, "Invalid request"));
        }

        var key = _key;
        if (key == null || !_isRunning || !SessionKey.Matches(key, request.Key))
        {
            return JsonConvert.SerializeObject(JsonRpcResponse.Fail(request.Id, KeyRejected,
                "Wrong or missing session key. Nothing was run."));
        }

        try
        {
            var result = _router.Route(request.Method, request.Params ?? new JObject());

            if (result.Success)
            {
                return JsonConvert.SerializeObject(
                    JsonRpcResponse.Success(request.Id, result.Data!));
            }
            else
            {
                return JsonConvert.SerializeObject(
                    JsonRpcResponse.Fail(request.Id,
                        (int)result.Error!.Code,
                        result.Error.Message,
                        JToken.FromObject(result.Error)));
            }
        }
        catch (Exception ex)
        {
            return JsonConvert.SerializeObject(
                JsonRpcResponse.Fail(request.Id, -32603, ex.Message));
        }
    }
}
