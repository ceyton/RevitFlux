using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitFlux.Server.Connection;

/// <summary>
/// Bridge to the RevitFlux plugin running inside Revit, over its named pipe or TCP.
/// Sends JSON-RPC requests and reads line-delimited responses.
/// </summary>
public sealed class RevitBridge : IDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly string? _pipeName;
    private readonly string? _key;
    private readonly TimeSpan _commandTimeout;
    private IDisposable? _connection;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private int _requestCounter;

    /// <param name="pipeName">Connect to this pipe instead of TCP.</param>
    /// <param name="key">Session key to send; null reads ~/.revitflux/session.key (TCP).</param>
    public RevitBridge(string host = "127.0.0.1", int port = 8090, int commandTimeoutSeconds = 300,
        string? pipeName = null, string? key = null)
    {
        _host = host;
        _port = port;
        _pipeName = pipeName;
        _key = key;
        _commandTimeout = TimeSpan.FromSeconds(commandTimeoutSeconds);
    }

    private string Endpoint => _pipeName != null ? $"pipe {_pipeName}" : $"{_host}:{_port}";

    private async Task EnsureConnectedAsync(CancellationToken ct)
    {
        if (_reader != null) return;

        Disconnect();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        Stream stream;
        try
        {
            if (_pipeName != null)
            {
                // CurrentUserOnly: refuse a pipe of that name created by another user.
                var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                _connection = pipe;
                await pipe.ConnectAsync(cts.Token);
                stream = pipe;
            }
            else
            {
                var client = new TcpClient();
                _connection = client;
                await client.ConnectAsync(_host, _port, cts.Token);
                stream = client.GetStream();
            }
        }
        catch (SocketException ex)
        {
            throw new RevitUnreachableException($"SocketError: {ex.SocketErrorCode}", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            throw new RevitUnreachableException(ex.Message, ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new RevitUnreachableException("connection attempt timed out", ex);
        }
        _reader = new StreamReader(stream, Encoding.UTF8);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
    }

    /// <summary>
    /// Send a JSON-RPC command to the Revit plugin and return the result.
    /// Opens a TCP connection per call (same pattern as the TS server).
    /// </summary>
    public async Task<JToken> SendCommandAsync(string method, JObject parameters, CancellationToken ct = default)
    {
        // Failures are returned, not thrown: MCP clients hide exception messages from the model.
        try
        {
            await EnsureConnectedAsync(ct);
        }
        catch (RevitUnreachableException ex)
        {
            return Failure(NotConnected,
                $"RevitFlux is not reachable on {Endpoint} ({ex.Message}). Nothing was run.",
                "Ask the user to open Revit with a project and click RevitFlux Switch on the RevitFlux ribbon tab " +
                "(it is off each time Revit starts), then retry. If the port was changed, check REVITFLUX_PORT " +
                "and ~/.revitflux/settings.json.");
        }

        var id = Interlocked.Increment(ref _requestCounter).ToString();
        var request = new JObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = parameters,
            ["id"] = id,
            ["key"] = _key ?? ReadKey()
        };
        var sent = false;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_commandTimeout);

        while (true)
        {
            string? line;
            try
            {
                if (!sent)
                {
                    sent = true;
                    await _writer!.WriteLineAsync(request.ToString(Formatting.None));
                }
                line = await _reader!.ReadLineAsync(cts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Failure("Timeout",
                    $"'{method}' got no reply from Revit within {_commandTimeout.TotalSeconds}s. It may still be running or may have completed.",
                    OutcomeUnknown);
            }
            catch (IOException)
            {
                line = null;
            }
            if (line == null)
                return Failure("ConnectionLost",
                    $"Revit closed the connection before replying to '{method}'. The operation may or may not have run.",
                    OutcomeUnknown);

            var response = JObject.Parse(line);
            if (response["id"]?.ToString() != id) continue;

            if (response["error"] != null)
            {
                // The plugin uses JSON-RPC `error` as a semantic application-failure channel
                // (CortexResult.Fail). MCP clients render any thrown exception as an opaque
                // "An error occurred invoking <tool>", hiding code/message/suggestion from the
                // model. So we surface the structured CortexError as a normal application
                // payload {"success": false, "error": {...}} that flows through to the LLM.
                var err = response["error"]!;
                if (err["code"]?.Type == JTokenType.Integer && err["code"]!.Value<int>() == KeyRejected)
                    return Failure("KeyRejected",
                        "The RevitFlux add-in rejected the session key. Nothing was run.",
                        $"The key ({(_pipeName != null ? "instances folder" : KeyPath)}) is written when RevitFlux is switched on. Switch it off and on in Revit; " +
                        "if that does not help, the add-in and this server are from different builds: run deploy.ps1.");
                var errorPayload = err["data"] is JObject structured
                    ? (JToken)structured.DeepClone()
                    : new JObject
                    {
                        ["message"] = err["message"]?.ToString() ?? "Unknown Revit error"
                    };
                return new JObject
                {
                    ["success"] = false,
                    ["error"] = errorPayload
                };
            }

            return response["result"] ?? JValue.CreateNull();
        }
    }

    internal const string NotConnected = "RevitNotConnected";

    /// <summary>JSON-RPC error code the plugin returns for a missing or wrong key.</summary>
    private const int KeyRejected = -32001;

    /// <summary>The plugin writes a new key each time it starts listening.</summary>
    internal static string KeyPath => Path.Combine(
        Environment.GetEnvironmentVariable("REVITFLUX_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".revitflux"),
        "session.key");

    private static string? ReadKey()
    {
        try { return File.ReadAllText(KeyPath).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private const string OutcomeUnknown =
        "Do not retry blindly: check the model first. Also check that Revit is still open and not showing a dialog.";

    internal static JObject Failure(string code, string message, string suggestion) => new()
    {
        ["success"] = false,
        ["error"] = new JObject { ["code"] = code, ["message"] = message, ["suggestion"] = suggestion }
    };

    private sealed class RevitUnreachableException(string message, Exception inner) : Exception(message, inner);

    private void Disconnect()
    {
        // A pipe the plugin already closed throws when the writer flushes on dispose.
        try { _writer?.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        _reader?.Dispose();
        _connection?.Dispose();
        _reader = null;
        _writer = null;
        _connection = null;
    }

    public void Dispose() => Disconnect();
}

/// <summary>
/// Manages a per-request connection to the Revit plugin: the pipe of the chosen Revit when
/// add-ins announce themselves in the instances folder, else TCP on the configured port.
/// Serializes access (only one command at a time, like the TS mutex).
/// </summary>
public sealed class RevitConnectionManager
{
    /// <summary>
    /// waitSeconds given through run_tool: wrappers do not declare it, so it travels with the
    /// call and is added to the request here.
    /// </summary>
    public static readonly AsyncLocal<double?> RequestedWait = new();

    /// <summary>idempotencyKey given through run_tool: the plugin runs a write with the same key once.</summary>
    public static readonly AsyncLocal<string?> RequestedKey = new();

    /// <summary>ifRevision given through run_tool: the plugin runs the write only at that model revision.</summary>
    public static readonly AsyncLocal<long?> RequestedRevision = new();

    /// <summary>
    /// Set by batch_execute while it runs each wrapper: the call is recorded instead of sent,
    /// and all of them go to Revit together.
    /// </summary>
    public static readonly AsyncLocal<List<JObject>?> Collect = new();

    /// <summary>What a wrapper gets back while its call is being collected.</summary>
    internal static JObject Collected => new() { ["success"] = true, ["batched"] = true };

    private readonly SemaphoreSlim _mutex = new(1, 1);
    private int _waiting;

    /// <summary>Calls that may wait for Revit behind the one being sent; the next is refused at
    /// once, before anything runs (the add-in has the same limit for all clients together).</summary>
    public int MaxWaiting { get; set; } = 64;

    private readonly int _port;
    private readonly string? _instancesFolder;
    private int? _chosen;
    private int? _announced;

    /// <summary>Front-first window owners; replaced in tests.</summary>
    public Func<IReadOnlyList<int>> WindowOrder { get; set; } = RevitInstances.WindowOrder;

    /// <summary>Whether a pid still runs Revit; replaced in tests.</summary>
    public Func<int, bool>? IsAlive { get; set; }

    /// <param name="instancesFolder">Where add-ins announce their pipes; null uses TCP only.</param>
    public RevitConnectionManager(int port = 8090, string? instancesFolder = null)
    {
        _port = port;
        _instancesFolder = instancesFolder;
    }

    private List<RevitInstance> Live() =>
        _instancesFolder == null ? new() : RevitInstances.List(_instancesFolder, IsAlive);

    /// <summary>document action=instances: the Revits running RevitFlux.</summary>
    public JObject ListInstances()
    {
        var live = Live();
        var current = RevitInstances.Pick(live, _chosen, WindowOrder());
        return RevitInstances.Describe(live, current?.Pid);
    }

    /// <summary>document action=use: send the next calls to this Revit.</summary>
    public JObject Use(int pid)
    {
        var live = Live();
        if (live.All(i => i.Pid != pid))
            return RevitBridge.Failure("UnknownInstance", $"No running Revit with RevitFlux has pid {pid}.",
                "List them with document action=instances.");
        _chosen = pid;
        _announced = pid;
        return RevitInstances.Describe(live, pid);
    }

    public async Task<JToken> ExecuteAsync(string method, JObject parameters, CancellationToken ct = default)
        => await ExecuteAsync(method, parameters, commandTimeoutSeconds: 300, ct);

    /// <summary>
    /// Overload with explicit command timeout — use for long-running operations
    /// such as IFC export on large models.
    /// </summary>
    public async Task<JToken> ExecuteAsync(string method, JObject parameters, int commandTimeoutSeconds, CancellationToken ct = default)
    {
        if (Collect.Value is { } collected)
        {
            collected.Add(new JObject { ["method"] = method, ["params"] = parameters });
            return Collected;
        }
        if (RequestedWait.Value is double wait && parameters["waitSeconds"] == null)
            parameters["waitSeconds"] = wait;
        if (RequestedKey.Value is string key && parameters["idempotencyKey"] == null)
            parameters["idempotencyKey"] = key;
        if (RequestedRevision.Value is long revision && parameters["ifRevision"] == null)
            parameters["ifRevision"] = revision;
        if (Interlocked.Increment(ref _waiting) > MaxWaiting)
        {
            var waiting = Interlocked.Decrement(ref _waiting);
            return RevitBridge.Failure("Busy",
                $"Revit is busy: {waiting} calls from this session are waiting. '{method}' did NOT run; nothing was changed.",
                "Wait for the calls already sent, then send it again.");
        }
        try { await _mutex.WaitAsync(ct); }
        finally { Interlocked.Decrement(ref _waiting); }
        try
        {
            var live = Live();
            if (live.Count == 0)
            {
                // No add-in announced a pipe (older add-in): TCP with the shared key file.
                using var tcp = new RevitBridge(port: _port, commandTimeoutSeconds: commandTimeoutSeconds);
                return await tcp.SendCommandAsync(method, parameters, ct);
            }

            var target = RevitInstances.Pick(live, _chosen, WindowOrder());
            if (target == null)
                return RevitBridge.Failure("SeveralRevits",
                    $"{live.Count} Revits run RevitFlux and none was chosen. Nothing was run.",
                    "Pick one with document action=use pid=<pid>; list: " + string.Join("; ",
                        live.Select(i => $"{i.Pid} Revit {i.Version} '{i.Title}'")));
            // Calls keep going to the same Revit until it closes or another is chosen.
            _chosen = target.Pid;

            JToken result;
            using (var pipe = new RevitBridge(pipeName: target.Pipe, key: target.Key, commandTimeoutSeconds: commandTimeoutSeconds))
                result = await pipe.SendCommandAsync(method, parameters, ct);
            if (target.Port is int port && result["error"]?["code"]?.ToString() == RevitBridge.NotConnected)
            {
                using var tcp = new RevitBridge(port: port, key: target.Key, commandTimeoutSeconds: commandTimeoutSeconds);
                result = await tcp.SendCommandAsync(method, parameters, ct);
            }

            // With several Revits, say once which one answered.
            if (live.Count > 1 && _announced != target.Pid && result is JObject reply)
            {
                _announced = target.Pid;
                reply["_revit"] = $"Revit {target.Version} pid {target.Pid} '{target.Title}' ({live.Count} running; document action=instances|use)";
            }
            return result;
        }
        finally
        {
            _mutex.Release();
        }
    }

    /// <summary>
    /// Reads the port from settings or environment, same logic as the TS server.
    /// </summary>
    public static int ResolvePort()
    {
        var envPort = Environment.GetEnvironmentVariable("REVITFLUX_PORT");
        if (!string.IsNullOrEmpty(envPort) && int.TryParse(envPort, out var ep) && ep > 0 && ep <= 65535)
            return ep;

        try
        {
            var settingsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".revitflux", "settings.json");
            if (File.Exists(settingsPath))
            {
                var json = JObject.Parse(File.ReadAllText(settingsPath));
                var port = json["Port"]?.Value<int>();
                if (port is > 0 and <= 65535) return port.Value;
            }
        }
        catch { }

        return 8090;
    }
}
