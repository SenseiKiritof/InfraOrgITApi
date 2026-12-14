using System.Net;
using System.Text;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// Minimal Data Plane API over loopback, enough for a backend delete to reach its
/// guards: the version, the backend list, one frontend that owns the backend as
/// <c>default_backend</c>, and the backend switching rules. Any write is refused
/// so a test that expects a refusal cannot silently succeed by accident.
/// </summary>
internal sealed class FakeDataPlaneApi : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly List<(HttpMethod Method, string Path)> _requests = [];

    public string BaseUrl { get; }
    public IReadOnlyList<(HttpMethod Method, string Path)> Requests =>
        _requests;
    /// <summary>
    /// Answers the configuration version with this body instead of the number:
    /// an empty body exercises "version not available" on the read path.
    /// </summary>
    public string? VersionBody { get; init; }
    /// <summary>
    /// Answers the raw configuration with this body instead of a global block:
    /// an empty body exercises "raw not available" on the read path.
    /// </summary>
    public string? RawBody { get; init; }
    /// <summary>
    /// Fails the raw read with a 500: the snapshot cannot be taken although the
    /// configuration version is readable.
    /// </summary>
    public bool FailRawRead { get; init; }

    private FakeDataPlaneApi(string owningFrontend)
    {
        var port = FreePort();
        BaseUrl = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        _loop = Task.Run(() => LoopAsync(owningFrontend, _stop.Token));
    }

    public static FakeDataPlaneApi Start(
        string owningFrontend,
        string? versionBody = null,
        string? rawBody = null,
        bool failRawRead = false) =>
        new(owningFrontend)
        {
            VersionBody = versionBody,
            RawBody = rawBody,
            FailRawRead = failRawRead
        };

    private async Task LoopAsync(string owningFrontend, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception) when (ct.IsCancellationRequested ||
                                    !_listener.IsListening)
            {
                return;
            }
            try
            {
                var method = new HttpMethod(context.Request.HttpMethod);
                var path = context.Request.Url?.AbsolutePath ?? "";
                lock (_requests) _requests.Add((method, path));
                var (status, body) = Route(method, path, owningFrontend);
                context.Response.StatusCode = (int)status;
                if (body.Length > 0)
                {
                    var bytes = Encoding.UTF8.GetBytes(body);
                    context.Response.ContentType = "application/json";
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes, ct);
                }
            }
            finally
            {
                context.Response.Close();
            }
        }
    }

    private (HttpStatusCode Status, string Body) Route(
        HttpMethod method, string path, string owningFrontend)
    {
        const string prefix = "/v3/services/haproxy/configuration";
        if (method == HttpMethod.Get && path == "/v3/info")
            return (HttpStatusCode.OK, """{"api":{"version":"v3.0"}}""");
        if (method == HttpMethod.Get && path == prefix + "/version")
            return (HttpStatusCode.OK, VersionBody ?? "7");
        if (method == HttpMethod.Get && path == prefix + "/raw")
        {
            if (FailRawRead)
                return (HttpStatusCode.InternalServerError,
                    """{"message":"raw non leggibile"}""");
            return (HttpStatusCode.OK,
                RawBody ?? "global\n    daemon\n");
        }
        if (method == HttpMethod.Get && path == prefix + "/backends")
            return (HttpStatusCode.OK,
                """[{"name":"be_main","mode":"http"},{"name":"be_free","mode":"http"}]""");
        if (method == HttpMethod.Get && path == prefix + "/defaults")
            return (HttpStatusCode.OK, """[{"name":"d","mode":"http"}]""");
        if (method == HttpMethod.Get && path == prefix + "/frontends")
            return (HttpStatusCode.OK,
                $$"""[{"name":"{{owningFrontend}}","default_backend":"be_main"}]""");
        if (method == HttpMethod.Get && path.EndsWith(
                "/backend_switching_rules", StringComparison.Ordinal))
            return (HttpStatusCode.OK, "[]");
        // Anything else is a write this test must never allow through.
        return (HttpStatusCode.Forbidden, """{"message":"stub refuses writes"}""");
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
            // The listener was stopped mid-request: nothing to report.
        }
        _listener.Close();
        _stop.Dispose();
    }
}
