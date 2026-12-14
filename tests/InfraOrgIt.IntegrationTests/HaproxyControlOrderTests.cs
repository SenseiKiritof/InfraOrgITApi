using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using InfraOrgIt.Api.BuildingBlocks.Auth;
using InfraOrgIt.Api.BuildingBlocks.Security;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// PART C 5: on every HAProxy write route the configuration version is checked
/// after the 404 for what the caller cannot see and after the 403 on the role,
/// so a caller without rights gets 403 (or 404) instead of 400.
/// </summary>
public sealed class HaproxyControlOrderTests : IAsyncLifetime
{
    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("HaproxyOrder");
        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("ConnectionStrings:MySql", _connectionString);
                builder.UseSetting("Auth:SecureCookies", "false");
                builder.UseSetting("Auth:BootstrapAdminUsername", "");
                builder.UseSetting("Oidc:Issuer",
                    "http://localhost:8080/realms/test");
                builder.UseSetting("Oidc:ClientId", "test");
                builder.UseSetting("Oidc:ClientSecret", "test");
                builder.UseSetting("Oidc:RedirectUri",
                    "http://localhost:3000/auth/callback");
                builder.UseSetting("Frontend:BaseUrl",
                    "http://localhost:3000");
                builder.UseSetting("ServerAccess:CurrentKeyVersion", "1");
                builder.UseSetting("ServerAccess:CredentialKeys:1",
                    Convert.ToBase64String(
                        Enumerable.Range(0, 32).Select(x => (byte)x).ToArray()));
                builder.UseSetting("Haproxy:RefreshEnabled", "false");
            });
    }

    public Task DisposeAsync()
    {
        _factory?.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// A user without ServerAdmin who omits the If-Match header must get 403,
    /// not the 400 that the version guard would produce if it ran first.
    /// </summary>
    [Fact]
    public async Task Write_without_rights_and_without_version_is_forbidden_not_bad_request()
    {
        var seeded = await SeedInstanceAsync("order");
        using var reader = await ClientForAsync("order.reader",
            seeded.ProviderEnvironmentId, serverAdmin: false);

        var cases = new List<(string Method, string Path, object? Body)>
        {
            ("POST", $"/api/haproxy/instances/{seeded.InstanceId}/config",
                new { raw = "global\n" }),
            ("PUT", $"/api/haproxy/instances/{seeded.InstanceId}/raw",
                new { raw = "global\n" }),
            ("PUT", $"/api/haproxy/instances/{seeded.InstanceId}/routes",
                new { host = "a.test", path = "/", backend = "be" }),
            ("DELETE",
                $"/api/haproxy/instances/{seeded.InstanceId}/routes",
                new { host = "a.test", path = "/" }),
            ("PUT",
                $"/api/haproxy/instances/{seeded.InstanceId}/frontends/fe_main",
                new { mode = "http" }),
            ("PUT",
                $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_main",
                new { mode = "http" })
        };

        foreach (var (method, path, body) in cases)
        {
            using var response = await SendAsync(
                reader, new HttpMethod(method), path, body);
            Assert.True(
                response.StatusCode is HttpStatusCode.Forbidden
                    or HttpStatusCode.NotFound,
                $"{method} {path}: atteso 403/404, ricevuto " +
                $"{(int)response.StatusCode}");
        }
    }

    /// <summary>
    /// The backend create/delete and the server writes are on the same
    /// haproxy-apply policy (10/min per user), so they are checked on a second
    /// reader instead of in the loop above: the limiter is real and a longer
    /// list would only prove it.
    /// </summary>
    [Fact]
    public async Task Backend_and_server_writes_without_rights_are_forbidden()
    {
        var seeded = await SeedInstanceAsync("order2");
        using var reader = await ClientForAsync("order2.reader",
            seeded.ProviderEnvironmentId, serverAdmin: false);

        var cases = new List<(string Method, string Path, object? Body)>
        {
            ("POST", $"/api/haproxy/instances/{seeded.InstanceId}/backends",
                new { name = "be_new", mode = "http" }),
            ("DELETE",
                $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_main",
                null),
            ("POST",
                $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_main/servers",
                new { name = "srv1", address = "10.0.0.9", port = 8080 }),
            ("PUT",
                $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_main/servers/srv1",
                new { name = "srv1", address = "10.0.0.9", port = 8080 }),
            ("DELETE",
                $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_main/servers/srv1",
                null)
        };

        foreach (var (method, path, body) in cases)
        {
            using var response = await SendAsync(
                reader, new HttpMethod(method), path, body);
            Assert.True(
                response.StatusCode is HttpStatusCode.Forbidden
                    or HttpStatusCode.NotFound,
                $"{method} {path}: atteso 403/404, ricevuto " +
                $"{(int)response.StatusCode}");
        }
    }

    /// <summary>
    /// A caller with rights but no If-Match still gets 400: the guard is not
    /// removed, only reordered.
    /// </summary>
    [Fact]
    public async Task Write_with_rights_and_without_version_is_bad_request()
    {
        var seeded = await SeedInstanceAsync("ok");
        using var admin = await ClientForAsync("order.admin",
            seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendAsync(
            admin, HttpMethod.Post,
            $"/api/haproxy/instances/{seeded.InstanceId}/config",
            new { raw = "global\n" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("configuration_version_required", body);
    }

    /// <summary>
    /// A wrong instance id gives 404 before the version guard, for a caller
    /// that has rights.
    /// </summary>
    [Fact]
    public async Task Write_to_an_unknown_instance_is_not_found()
    {
        var seeded = await SeedInstanceAsync("gone");
        using var admin = await ClientForAsync("gone.admin",
            seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendAsync(
            admin, HttpMethod.Post, "/api/haproxy/instances/999999/config",
            new { raw = "global\n" });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <summary>
    /// The version guard still fires on the structured writes: a missing
    /// If-Match gives 400 with the dedicated code, not a silent apply.
    /// The full 409 drift path needs a reachable Data Plane API and is covered
    /// by the live tests on tools/haproxy-test.
    /// The six writes here all run on haproxy-apply (10/min per user) through a
    /// single client, which leaves room under the limiter.
    /// </summary>
    [Fact]
    public async Task Structured_writes_return_400_without_version()
    {
        var seeded = await SeedInstanceAsync("ver");
        using var admin = await ClientForAsync("ver.admin",
            seeded.ProviderEnvironmentId, serverAdmin: true);

        var writes = new List<(HttpMethod Method, string Path, object Body)>
        {
            (HttpMethod.Post,
                $"/api/haproxy/instances/{seeded.InstanceId}/config",
                new { raw = "global\n" }),
            (HttpMethod.Post,
                $"/api/haproxy/instances/{seeded.InstanceId}/backends",
                new { name = "be_new", mode = "http" }),
            (HttpMethod.Delete,
                $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_main",
                new { }),
            (HttpMethod.Post,
                $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_main/servers",
                new { name = "srv1", address = "10.0.0.9", port = 8080 }),
            (HttpMethod.Put,
                $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_main/servers/srv1",
                new { name = "srv1", address = "10.0.0.9", port = 8080 }),
            (HttpMethod.Delete,
                $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_main/servers/srv1",
                new { })
        };

        foreach (var (method, path, body) in writes)
        {
            using var noVersion = await SendAsync(
                admin, method, path, body);
            Assert.Equal(HttpStatusCode.BadRequest, noVersion.StatusCode);
            var payload = await noVersion.Content.ReadAsStringAsync();
            Assert.Contains("configuration_version_required", payload);
        }
    }

    /// <summary>
    /// A refused backend delete leaves an audit row. The 409 has to come out of
    /// the real HTTP path, so this test points the instance at a stub Data Plane
    /// API: configuring it as "the delete works" would prove nothing about the
    /// refusal.
    /// </summary>
    [Fact]
    public async Task Refused_backend_delete_is_audited()
    {
        await using var api = FakeDataPlaneApi.Start(owningFrontend: "fe_main");
        var seeded = await SeedInstanceAsync("audit", api.BaseUrl);
        using var admin = await ClientForAsync("audit.admin",
            seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendWithMatchAsync(
            admin, HttpMethod.Delete,
            $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_main",
            null, "7");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("backend_in_use", body);
        Assert.Contains("default_backend", body);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var audited = await db.AuditEvents.AsNoTracking()
            .Where(x => x.Action == "haproxy.backend.delete")
            .ToListAsync();
        Assert.Single(audited);
        Assert.Equal("Error", audited[0].Outcome);
        Assert.Equal("backend_in_use", audited[0].ErrorCode);
        // The refusal happens before the snapshot and before the transaction.
        Assert.DoesNotContain(api.Requests,
            x => x.Method == HttpMethod.Delete);
    }

    /// <summary>
    /// The snapshot is mandatory and the real read path enforces it: the version
    /// is readable (so the guard is not the cause) but the raw cannot be taken,
    /// either because the read fails or because the body is empty. The delete
    /// answers 502 haproxy_config_failed and no DELETE reaches the stub.
    /// The backend used here has no references, so the snapshot guard is the
    /// first thing that fails.
    /// </summary>
    [Theory]
    [InlineData("", false)]
    [InlineData(null, true)]
    public async Task Delete_backend_refuses_when_the_snapshot_cannot_be_taken(
        string? rawBody, bool failRawRead)
    {
        await using var api = FakeDataPlaneApi.Start("fe_main",
            rawBody: rawBody, failRawRead: failRawRead);
        var seeded = await SeedInstanceAsync("nosnap", api.BaseUrl);
        using var admin = await ClientForAsync("nosnap.admin",
            seeded.ProviderEnvironmentId, serverAdmin: true);

        using var response = await SendWithMatchAsync(
            admin, HttpMethod.Delete,
            $"/api/haproxy/instances/{seeded.InstanceId}/backends/be_free",
            null, "7");
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("haproxy_config_failed", body);

        Assert.DoesNotContain(api.Requests,
            x => x.Method == HttpMethod.Delete);
    }

    private sealed record Seeded(int ProviderEnvironmentId, int InstanceId);

    private async Task<Seeded> SeedInstanceAsync(
        string suffix, string? baseUrl = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var provider = new Provider { Name = "Order Provider " + suffix };
        var environment = new EnvironmentDefinition
        {
            Name = "Order Env " + suffix,
            Description = ""
        };
        db.Providers.Add(provider);
        db.EnvironmentDefinitions.Add(environment);
        await db.SaveChangesAsync();
        var providerEnvironment = new ProviderEnvironment
        {
            ProviderId = provider.Id,
            EnvironmentDefinitionId = environment.Id
        };
        db.ProviderEnvironments.Add(providerEnvironment);
        await db.SaveChangesAsync();
        var server = new Server
        {
            ProviderEnvironmentId = providerEnvironment.Id,
            Name = "Order proxy " + suffix,
            IpAddress = "10.70.0.1",
            Hostname = "order.local"
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();
        var instance = new HaproxyInstance
        {
            ServerId = server.Id,
            Name = "hap-order-" + suffix,
            BaseUrl = baseUrl ?? "http://127.0.0.1:5555",
            Transport = "Direct",
            ApiVersion = "v3"
        };
        if (baseUrl is not null)
        {
            // The stub needs no credentials; the real path does, so the guard at
            // the top of each handler has to be satisfied with placeholders.
            var cipher = scope.ServiceProvider
                .GetRequiredService<CredentialCipher>();
            var (secret, keyVersion) = cipher.Encrypt("stub");
            instance.Username = "stub";
            instance.EncryptedPassword = secret;
            instance.PasswordKeyVersion = keyVersion;
        }
        db.HaproxyInstances.Add(instance);
        await db.SaveChangesAsync();
        return new Seeded(providerEnvironment.Id, instance.Id);
    }

    private async Task<HttpClient> ClientForAsync(
        string username, int providerEnvironmentId, bool serverAdmin)
    {
        var client = await CreateUserClientAsync(username);
        if (!serverAdmin) return client;
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var user = await db.Users.SingleAsync(x => x.Username == username);
        var group = new Group
        {
            Name = "Group " + Guid.NewGuid().ToString("N")[..8]
        };
        db.Groups.Add(group);
        await db.SaveChangesAsync();
        db.GroupUsers.Add(new GroupUser
        {
            GroupsId = group.Id, UsersId = user.Id
        });
        var role = await db.Roles.SingleAsync(x => x.Name == "ServerAdmin");
        db.ProviderEnvironmentGroupRoles.Add(new ProviderEnvironmentGroupRole
        {
            ProviderEnvironmentId = providerEnvironmentId,
            GroupId = group.Id,
            RoleId = role.Id
        });
        await db.SaveChangesAsync();
        return client;
    }

    private async Task<HttpClient> CreateUserClientAsync(string username)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var user = await db.Users.SingleOrDefaultAsync(
            x => x.Username == username);
        if (user is null)
        {
            user = new User
            {
                Username = username, Name = "Test", Surname = "User"
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();
        }
        var sessions = scope.ServiceProvider
            .GetRequiredService<ISessionStore>();
        var sessionId = sessions.Create(new SessionData(
            username, "Test", "User", null,
            DateTimeOffset.UtcNow.AddHours(1), null, "csrf",
            ["ServerAdmin"]));
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("Cookie",
            $"{SessionCookie.Session(false)}={sessionId}");
        return client;
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string url, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendWithMatchAsync(
        HttpClient client, HttpMethod method, string url, object? body,
        string ifMatch)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }
}
