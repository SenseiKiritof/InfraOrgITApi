using System.Net;
using System.Text;
using System.Text.Json;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// A Data Plane API over loopback whose answers a test can steer per node: the
/// configuration version, whether a raw read fails, and whether a write is
/// accepted. It records every write so a test can tell "the commit landed" from
/// "the request never arrived". Requests are handled concurrently: a hanging
/// commit must not block the calls the recovery path still needs.
/// </summary>
internal sealed class FakeClusterNodeApi : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly object _gate = new();
    private readonly List<(HttpMethod Method, string Path)> _writes = [];
    private int _version;
    private bool _breakRuntimeAfterWrite;
    private bool _failRuntime;
    /// <summary>
    /// The configuration the node currently serves. The commit replaces it with
    /// the post-apply text and a restore puts the pre-apply text back, so a test
    /// can compare the content and not only the state.
    /// </summary>
    private string _raw = "global\n    daemon\n    # version 1\n";

    public string Raw
    {
        get { lock (_gate) return _raw; }
    }

    /// <summary>The configuration read back, for a content comparison.</summary>
    public string ReadRaw() => Raw;

    /// <summary>
    /// Completes when the commit has landed on this stub, so a test can cancel the
    /// request exactly while the recovery path is still running.
    /// </summary>
    public Task Committed => _committed.Task;
    private readonly TaskCompletionSource _committed =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>
    /// Completes when a restore has landed on this stub, so a test can wait on the
    /// event instead of sleeping while the recovery path runs.
    /// </summary>
    public Task Restored => _restored.Task;
    private readonly TaskCompletionSource _restored =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string BaseUrl { get; }
    public int Version
    {
        get { lock (_gate) return _version; }
        set { lock (_gate) _version = value; }
    }
    /// <summary>When set, every raw read fails with a 500.</summary>
    public bool FailRawReads { get; set; }
    /// <summary>When false, a raw write answers 500 instead of landing.</summary>
    public bool AcceptWrites { get; set; } = true;
    /// <summary>When set, the process probe never answers (a timeout).</summary>
    public bool HangForever { get; set; }
    /// <summary>
    /// When set, the commit hangs and then answers 504 without writing: the
    /// client times out and the outcome is unknown, as with a lost response.
    /// </summary>
    public bool HangOnCommit { get; set; }
    /// <summary>
    /// How long a hanging answer waits before returning. Short in tests so a
    /// deliberate timeout costs a second and not ten.
    /// </summary>
    public TimeSpan HangFor { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>
    /// Turns the runtime failure back off: the raw write lands and the health
    /// check succeeds again. A test that reuses the same stub needs it.
    /// </summary>
    public void HealRuntime()
    {
        _breakRuntimeAfterWrite = false;
        lock (_gate) _failRuntime = false;
    }
    /// <summary>
    /// When set, the raw write lands and every later process probe fails: the
    /// commit happened, the health check does not.
    /// </summary>
    public void BreakRuntimeAfterWrite() => _breakRuntimeAfterWrite = true;
    /// <summary>
    /// When set, a restore (a raw write whose body carries the pre-apply text)
    /// is refused, so the rollback fails.
    /// </summary>
    public bool RefuseRestore { get; set; }
    public IReadOnlyList<(HttpMethod Method, string Path)> Writes
    {
        get { lock (_gate) return _writes.ToList(); }
    }

    public static FakeClusterNodeApi Start(
        int version, string owningFrontend = "fe_shared") =>
        new(version, owningFrontend);

    private readonly string _owningFrontend;

    private FakeClusterNodeApi(int version, string owningFrontend)
    {
        _owningFrontend = owningFrontend;
        _version = version;
        var port = FreePort();
        BaseUrl = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        _loop = Task.Run(LoopAsync);
    }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception)
            {
                return;
            }
            // Each request runs on its own task: a deliberately slow answer must
            // not block the other calls the recovery path still needs.
            _ = HandleAsync(context);
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            var method = new HttpMethod(context.Request.HttpMethod);
            var path = context.Request.Url?.AbsolutePath ?? "";
            var body = await ReadBodyAsync(context);
            var (status, payload) = await RouteAsync(method, path, body,
                _owningFrontend);
            context.Response.StatusCode = (int)status;
            if (payload.Length > 0)
            {
                var bytes = Encoding.UTF8.GetBytes(payload);
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
            }
        }
        catch (Exception)
        {
            // The listener stopped or the client went away: nothing to report.
        }
        finally
        {
            try
            {
                context.Response.Close();
            }
            catch (Exception)
            {
                // Already closed.
            }
        }
    }

    private static async Task<string> ReadBodyAsync(HttpListenerContext context)
    {
        if (!context.Request.HasEntityBody) return "";
        using var reader = new StreamReader(context.Request.InputStream,
            Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private async Task<(HttpStatusCode Status, string Body)> RouteAsync(
        HttpMethod method, string path, string body,
        string owningFrontend)
    {
        const string config = "/v3/services/haproxy/configuration";
        if (method == HttpMethod.Get && path == "/v3/info")
            return (HttpStatusCode.OK, """{"api":{"version":"v3.0"}}""");
        if (method == HttpMethod.Get && path == config + "/version")
        {
            lock (_gate) return (HttpStatusCode.OK, _version.ToString());
        }
        if (method == HttpMethod.Get && path == config + "/raw")
        {
            if (FailRawReads)
                return (HttpStatusCode.InternalServerError,
                    """{"message":"raw non leggibile"}""");
            lock (_gate)
                return (HttpStatusCode.OK, Raw);
        }
        // The commit of a structured change: this is the write that lands (or
        // not) on the appliance.
        if (method == HttpMethod.Put &&
            path.StartsWith("/v3/services/haproxy/transactions/",
                StringComparison.Ordinal))
        {
            // Only the commit is a PUT on the transaction; the preflight opens and
            // deletes its own transaction with POST and DELETE, so it never hangs.
            if (HangOnCommit)
            {
                await Task.Delay(HangFor, _stop.Token);
                return (HttpStatusCode.GatewayTimeout, "{}");
            }
            if (!AcceptWrites)
                return (HttpStatusCode.InternalServerError,
                    """{"message":"commit rifiutato"}""");
            lock (_gate)
            {
                _version++;
                _failRuntime = _breakRuntimeAfterWrite;
                _raw = $"global\n    daemon\n    # version {_version}\n";
                _writes.Add((method, path));
            }
            _committed.TrySetResult();
            return (HttpStatusCode.Accepted, "");
        }
        // A restore goes through the raw endpoint and carries the pre-apply text.
        if (method == HttpMethod.Post && path == config + "/raw")
        {
            if (RefuseRestore)
                return (HttpStatusCode.InternalServerError,
                    """{"message":"restore rifiutato"}""");
            lock (_gate)
            {
                _version++;
                _raw = body;
                _writes.Add((method, path));
            }
            _restored.TrySetResult();
            return (HttpStatusCode.Accepted, "");
        }
        if (method == HttpMethod.Get && path == config + "/frontends")
            return (HttpStatusCode.OK,
                """[{"name":"fe_shared","mode":"http","default_backend":"be_shared"}]""");
        if (method == HttpMethod.Get && path == config + "/backends")
            return (HttpStatusCode.OK,
                """[{"name":"be_shared","mode":"http"}]""");
        if (method == HttpMethod.Get && path == config + "/defaults")
            return (HttpStatusCode.OK, """[{"name":"d","mode":"http"}]""");
        if (method == HttpMethod.Get && path == config + "/global")
            return (HttpStatusCode.OK, "{}");
        if (method == HttpMethod.Get &&
            path.EndsWith("/acls", StringComparison.Ordinal))
            return (HttpStatusCode.OK, "[]");
        if (method == HttpMethod.Get &&
            path.EndsWith("/backend_switching_rules", StringComparison.Ordinal))
            return (HttpStatusCode.OK, "[]");
        if (method == HttpMethod.Get &&
            path.EndsWith("/binds", StringComparison.Ordinal))
            return (HttpStatusCode.OK, "[]");
        if (method == HttpMethod.Get &&
            path == "/v3/services/haproxy/runtime/info")
        {
            if (HangForever)
                // Longer than the client timeout: the request never completes.
                await Task.Delay(HangFor, _stop.Token);
            lock (_gate)
            {
                if (_failRuntime)
                    return (HttpStatusCode.InternalServerError,
                        """{"message":"processo non sano"}""");
            }
            return (HttpStatusCode.OK,
                """[{"info":{"version":"3.2.25","uptime":1}}]""");
        }
        if (method == HttpMethod.Get &&
            path.StartsWith("/v3/services/haproxy/reloads/",
                StringComparison.Ordinal))
            return (HttpStatusCode.OK,
                """{"id":"r1","status":"succeeded"}""");
        if (method == HttpMethod.Get &&
            path.StartsWith("/v3/services/haproxy/transactions",
                StringComparison.Ordinal))
            return (HttpStatusCode.OK, """{"id":"tx1"}""");
        if (method == HttpMethod.Post &&
            path == "/v3/services/haproxy/transactions")
            return (HttpStatusCode.Created, """{"id":"tx1"}""");
        if (method != HttpMethod.Get)
        {
            lock (_gate) _writes.Add((method, path));
            return (HttpStatusCode.OK, "{}");
        }
        return (HttpStatusCode.NotFound, """{"message":"non trovato"}""");
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(
            IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_listener.IsListening) _listener.Stop();
        try
        {
            await _loop;
        }
        catch (Exception)
        {
            // Stopped mid-request.
        }
        _listener.Close();
        _stop.Dispose();
    }
}
