using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitFlux.Core.Security;

namespace RevitFlux.Plugin.Communication;

public class SocketService
{
    private TcpListener? _listener;
    private volatile bool _isRunning;
    private Thread? _listenerThread;
    private readonly CortexRouter _router;
    private readonly int _port;
    private readonly ConcurrentDictionary<TcpClient, byte> _activeClients = new();
    private readonly string _keyFile;
    private volatile string? _key;

    public bool IsRunning => _isRunning;

    /// <param name="keyFile">Where the session key is written; defaults to ~/.revitflux/session.key.</param>
    public SocketService(CortexRouter router, int port = 8090, string? keyFile = null)
    {
        _router = router;
        _port = port;
        _keyFile = keyFile ?? SessionKey.DefaultPath;
    }

    /// <summary>The key requests must carry while the service runs.</summary>
    public string? Key => _key;

    public void Start()
    {
        if (_isRunning) return;
        // A listener left over from a crashed accept loop still holds the port.
        try { _listener?.Stop(); } catch { }
        _listener = new TcpListener(IPAddress.Loopback, _port);
        // The port can stay busy for a moment after Stop() while sockets close.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                _listener.Start();
                break;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse && attempt < 5)
            {
                Thread.Sleep(200);
            }
        }
        // Written only once the port is ours: a second Revit that failed to bind must not
        // replace the key of the one that is listening.
        try
        {
            _key = SessionKey.Create(_keyFile);
        }
        catch
        {
            try { _listener.Stop(); } catch { }
            throw;
        }
        _isRunning = true;
        _listenerThread = new Thread(ListenForClients) { IsBackground = true };
        _listenerThread.Start();
    }

    public void Stop()
    {
        _isRunning = false;
        try { _listener?.Stop(); } catch { /* already stopped */ }

        // Close the active client connections too: a connection accepted before
        // Stop() would otherwise keep serving requests — e.g. stale commands
        // reaching a document that OnDocumentClosing is tearing down.
        foreach (var client in _activeClients.Keys)
        {
            try
            {
                client.Client.LingerState = new LingerOption(true, 0);
                client.Close();
            }
            catch { /* already gone */ }
        }
        _activeClients.Clear();
    }

    private void ListenForClients()
    {
        var failures = 0;
        while (_isRunning)
        {
            try
            {
                var client = _listener!.AcceptTcpClient();
                failures = 0;
                var thread = new Thread(HandleClient) { IsBackground = true };
                thread.Start(client);
            }
            catch (Exception) when (!_isRunning)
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
                // Real listener failure: release the port too, so Switch on can bind it again.
                _isRunning = false;
                try { _listener?.Stop(); } catch { }
                System.Diagnostics.Trace.WriteLine(
                    $"[RevitFlux] Listener crashed unexpectedly: {ex.Message}");
                break;
            }
        }
    }

    private void HandleClient(object? state)
    {
        var client = (TcpClient)state!;
        _activeClients.TryAdd(client, 0);
        // Covers the accept-vs-Stop race: a client registered after Stop()'s
        // sweep must not survive it.
        if (!_isRunning)
        {
            _activeClients.TryRemove(client, out _);
            client.Close();
            return;
        }
        try
        {
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };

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
            client.Close();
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
        if (key == null || !SessionKey.Matches(key, request.Key))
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
