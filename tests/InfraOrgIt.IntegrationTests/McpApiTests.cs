using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using InfraOrgIt.Api.BuildingBlocks.Auth;
using InfraOrgIt.Api.BuildingBlocks.Security;
using InfraOrgIt.Api.Infrastructure.Files;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using InfraOrgIt.Api.Infrastructure.Ssh;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InfraOrgIt.IntegrationTests;

public sealed class McpApiTests : IAsyncLifetime
{

    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;
    private readonly FakeSsh _ssh = new();

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("McpApiTests");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:MySql", _connectionString);
            builder.UseSetting("Auth:SecureCookies", "false");
            builder.UseSetting("Auth:BootstrapAdminUsername", "");
            builder.UseSetting("Oidc:Issuer", "http://localhost:8080/realms/test");
            builder.UseSetting("Oidc:ClientId", "test");
            builder.UseSetting("Oidc:ClientSecret", "test");
            builder.UseSetting("Oidc:RedirectUri", "http://localhost:3000/auth/callback");
            builder.UseSetting("Frontend:BaseUrl", "http://localhost:3000");
            builder.UseSetting("ServerAccess:CurrentKeyVersion", "1");
            builder.UseSetting("ServerAccess:CredentialKeys:1",
                Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray()));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISshConnector>();
                services.AddSingleton<ISshConnector>(_ssh);
            });
        });

    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Api_token_authentication_exposes_read_only_mcp_tools()
    {
        var seeded = await SeedServerAsync();
        using var session = await SessionClientAsync("mcp.user");

        var created = await SendAsync(session, HttpMethod.Post, "/api/api-tokens",
            new { name = "MCP test", scopes = "mcp:read", expiresInDays = 30 });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var createdDto = await ReadAsync(created);
        var rawToken = createdDto.GetProperty("token").GetString();
        Assert.NotNull(rawToken);
        Assert.StartsWith(ApiTokenService.Prefix, rawToken);

        var listed = await ReadAsync(await session.GetAsync("/api/api-tokens"));
        var listedItem = listed.EnumerateArray().Single();
        Assert.Equal("mcp:read", listedItem.GetProperty("scopes").GetString());
        Assert.False(listedItem.TryGetProperty("token", out _));

        using var mcp = McpClientFor(rawToken!);

        var unauthorized = await _factory.CreateClient()
            .PostAsJsonAsync("/mcp", InitializeBody(1));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        var initialize = await McpAsync(mcp, InitializeBody(1));
        Assert.True(initialize.TryGetProperty("result", out var initResult));
        Assert.True(initResult.TryGetProperty("serverInfo", out _));

        var tools = await McpAsync(mcp, new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/list"
        });
        var toolNames = tools.GetProperty("result").GetProperty("tools")
            .EnumerateArray()
            .Select(x => x.GetProperty("name").GetString())
            .ToList();
        Assert.Contains("list_servers", toolNames);
        Assert.Contains("get_server", toolNames);
        Assert.Contains("list_providers", toolNames);
        Assert.Contains("list_applications", toolNames);
        Assert.Contains("get_application", toolNames);
        Assert.Contains("list_projects", toolNames);
        Assert.Contains("get_project", toolNames);
        Assert.Contains("list_deployments", toolNames);
        Assert.Contains("list_reachability_tests", toolNames);
        Assert.Contains("get_topology", toolNames);
        Assert.Contains("list_executions", toolNames);
        Assert.Contains("list_server_actions", toolNames);
        Assert.Contains("list_application_actions", toolNames);
        var readTools = new[]
        {
            "list_servers", "list_server_actions", "list_application_actions",
            "list_providers", "get_server", "list_applications",
            "get_application", "list_projects", "get_project",
            "list_deployments", "list_reachability_tests", "get_topology",
            "list_executions", "list_haproxy_instances", "list_haproxy_routes",
            "list_haproxy_servers", "get_haproxy_metrics",
            "list_haproxy_certificates"
        };
        var actionTools = new[]
        {
            "run_application_action", "run_server_action",
            "set_haproxy_server_state", "run_reachability_tests",
            "get_mcp_agent", "request_mcp_permission"
        };
        var annotations = tools.GetProperty("result").GetProperty("tools")
            .EnumerateArray()
            .ToDictionary(
                x => x.GetProperty("name").GetString()!,
                x => x.GetProperty("annotations"));
        foreach (var name in readTools)
        {
            Assert.True(annotations[name].GetProperty("readOnlyHint").GetBoolean(),
                $"{name} deve essere read-only");
            Assert.False(annotations[name].TryGetProperty("destructiveHint", out _),
                $"{name} non deve dichiarare destructiveHint");
        }
        foreach (var name in actionTools)
        {
            Assert.False(annotations[name].GetProperty("readOnlyHint").GetBoolean(),
                $"{name} non deve essere read-only");
            Assert.True(annotations[name].TryGetProperty("destructiveHint", out _),
                $"{name} deve dichiarare destructiveHint o false esplicito");
        }
        foreach (var name in new[] { "run_application_action", "run_server_action",
                     "set_haproxy_server_state" })
            Assert.True(annotations[name].GetProperty("destructiveHint").GetBoolean(),
                $"{name} deve essere destructive");
        foreach (var name in new[] { "get_mcp_agent", "request_mcp_permission",
                     "run_reachability_tests" })
            Assert.False(annotations[name].GetProperty("destructiveHint").GetBoolean(),
                $"{name} non deve essere destructive");

        Assert.Contains("run_server_action", toolNames);
        Assert.Contains("set_haproxy_server_state", toolNames);
        Assert.Contains("list_haproxy_certificates", toolNames);
        Assert.Contains("get_haproxy_metrics", toolNames);
        Assert.Contains("list_haproxy_servers", toolNames);
        Assert.Contains("list_haproxy_routes", toolNames);
        Assert.Contains("list_haproxy_instances", toolNames);
        Assert.Contains("get_mcp_agent", toolNames);
        Assert.Contains("request_mcp_permission", toolNames);

        var resources = await McpAsync(mcp, new
        {
            jsonrpc = "2.0",
            id = 20,
            method = "resources/list"
        });
        var resourceUris = resources.GetProperty("result").GetProperty("resources")
            .EnumerateArray()
            .Select(x => x.GetProperty("uri").GetString())
            .ToList();
        Assert.Contains("infraorgit://inventory/summary", resourceUris);

        var templates = await McpAsync(mcp, new
        {
            jsonrpc = "2.0",
            id = 21,
            method = "resources/templates/list"
        });
        var templateUris = templates.GetProperty("result")
            .GetProperty("resourceTemplates")
            .EnumerateArray()
            .Select(x => x.GetProperty("uriTemplate").GetString())
            .ToList();
        Assert.Contains("infraorgit://servers/{id}", templateUris);
        Assert.Contains("infraorgit://applications/{id}", templateUris);

        var serverResource = await McpAsync(mcp, new
        {
            jsonrpc = "2.0",
            id = 22,
            method = "resources/read",
            @params = new { uri = $"infraorgit://servers/{seeded.Id}" }
        });
        var resourceText = serverResource.GetProperty("result")
            .GetProperty("contents").EnumerateArray().Single()
            .GetProperty("text").GetString();
        var resourcePayload = JsonDocument.Parse(resourceText!);
        Assert.Equal(seeded.Name,
            resourcePayload.RootElement.GetProperty("name").GetString());

        var prompts = await McpAsync(mcp, new
        {
            jsonrpc = "2.0",
            id = 23,
            method = "prompts/list"
        });
        var promptNames = prompts.GetProperty("result").GetProperty("prompts")
            .EnumerateArray()
            .Select(x => x.GetProperty("name").GetString())
            .ToList();
        Assert.Contains("diagnose-server", promptNames);
        Assert.Contains("application-impact", promptNames);

        var prompt = await McpAsync(mcp, new
        {
            jsonrpc = "2.0",
            id = 24,
            method = "prompts/get",
            @params = new
            {
                name = "diagnose-server",
                arguments = new Dictionary<string, string>
                {
                    ["serverId"] = seeded.Id.ToString()
                }
            }
        });
        var promptText = prompt.GetProperty("result").GetProperty("messages")
            .EnumerateArray().Single()
            .GetProperty("content").GetProperty("text").GetString();
        Assert.Contains(seeded.Id.ToString(), promptText);

        var call = await McpAsync(mcp, new
        {
            jsonrpc = "2.0",
            id = 3,
            method = "tools/call",
            @params = new
            {
                name = "list_servers",
                arguments = new { q = seeded.Name }
            }
        });
        var content = call.GetProperty("result").GetProperty("content")
            .EnumerateArray().Single();
        Assert.Equal("text", content.GetProperty("type").GetString());
        var payload = JsonDocument.Parse(content.GetProperty("text").GetString()!);
        var server = payload.RootElement.GetProperty("items").EnumerateArray().Single();
        Assert.Equal(seeded.Id, server.GetProperty("id").GetInt32());
        Assert.Equal(seeded.Name, server.GetProperty("name").GetString());

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var audit = await db.AuditEvents.SingleAsync(x => x.Action == "list_servers");
            Assert.Equal("McpToolCall", audit.Kind);
            Assert.Equal("Ok", audit.Outcome);
            Assert.Equal("mcp.user", audit.ActorUsername);
            Assert.NotNull(audit.ClientId);

            var resourceAudit = await db.AuditEvents
                .SingleAsync(x => x.Action == "read_resource");
            Assert.Equal("Ok", resourceAudit.Outcome);
            Assert.Equal(seeded.Id, resourceAudit.ServerId);
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var userId = await db.Users
                .Where(x => x.Username == "mcp.user")
                .Select(x => x.Id)
                .SingleAsync();
            const string noScopesToken = "itk_noscopes";
            db.ApiTokens.Add(new ApiToken
            {
                UserId = userId,
                Name = "no scopes",
                TokenHash = ApiTokenService.Hash(noScopesToken),
                Scopes = "",
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var noScopes = McpClientFor("itk_noscopes");
        var denied = await noScopes.PostAsJsonAsync("/mcp", InitializeBody(99));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var tokenId = createdDto.GetProperty("id").GetInt32();
        var revoked = await SendAsync(session, HttpMethod.Delete,
            $"/api/api-tokens/{tokenId}");
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);

        var afterRevoke = await mcp.PostAsJsonAsync("/mcp", InitializeBody(4));
        Assert.Equal(HttpStatusCode.Unauthorized, afterRevoke.StatusCode);
    }

    [Fact]
    public async Task System_admin_lists_and_revokes_other_users_tokens()
    {
        using var owner = await SessionClientAsync("token.owner");
        var created = await SendAsync(owner, HttpMethod.Post, "/api/api-tokens",
            new { name = "leaked", scopes = "mcp:read", expiresInDays = 30 });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var createdDto = await ReadAsync(created);
        var tokenId = createdDto.GetProperty("id").GetInt32();
        using var mcp = McpClientFor(createdDto.GetProperty("token").GetString()!);

        using var other = await SessionClientAsync("token.other");
        var otherList = await ReadAsync(await other.GetAsync("/api/api-tokens"));
        Assert.DoesNotContain(otherList.EnumerateArray(),
            x => x.GetProperty("id").GetInt32() == tokenId);
        var notOwner = await SendAsync(other, HttpMethod.Delete,
            $"/api/api-tokens/{tokenId}");
        Assert.Equal(HttpStatusCode.NotFound, notOwner.StatusCode);

        using var admin = await SessionClientAsync("token.admin", systemAdmin: true);
        var adminList = await ReadAsync(await admin.GetAsync("/api/api-tokens"));
        var row = adminList.EnumerateArray()
            .Single(x => x.GetProperty("id").GetInt32() == tokenId);
        Assert.Equal("token.owner", row.GetProperty("username").GetString());

        var revoked = await SendAsync(admin, HttpMethod.Delete,
            $"/api/api-tokens/{tokenId}");
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);

        var afterRevoke = await mcp.PostAsJsonAsync("/mcp", InitializeBody(1));
        Assert.Equal(HttpStatusCode.Unauthorized, afterRevoke.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var audit = await db.AuditEvents.SingleAsync(
            x => x.Action == "api_token_revoke" && x.TargetId == tokenId);
        Assert.Equal("token.admin", audit.ActorUsername);
    }

    [Fact]
    public async Task Unauthenticated_mcp_request_advertises_protected_resource_metadata()
    {
        var unauthorized = await _factory.CreateClient()
            .PostAsJsonAsync("/mcp", InitializeBody(1));

        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        var challenge = Assert.Single(unauthorized.Headers.WwwAuthenticate);
        Assert.Equal("Bearer", challenge.Scheme);
        Assert.Equal(
            "resource_metadata=\"http://localhost:3000/.well-known/oauth-protected-resource\"",
            challenge.Parameter);

        const string token = "itk_metadata";
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var user = new User
            {
                Username = "mcp.metadata",
                Name = "Test",
                Surname = "User"
            };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            db.ApiTokens.Add(new ApiToken
            {
                UserId = user.Id,
                Name = "metadata",
                TokenHash = ApiTokenService.Hash(token),
                Scopes = "mcp:read",
                CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var mcp = McpClientFor(token);
        var initialize = await McpAsync(mcp, InitializeBody(2));
        Assert.True(initialize.TryGetProperty("result", out _));
    }

    [Fact]
    public async Task Mcp_read_tools_return_providers_catalog_topology_and_deny_executions()
    {
        var seeded = await SeedServerAsync();
        var catalog = await SeedCatalogAsync(seeded.Id);

        using var session = await SessionClientAsync("mcp.read");
        var created = await SendAsync(session, HttpMethod.Post, "/api/api-tokens",
            new { name = "MCP read", scopes = "mcp:read" });
        var rawToken = (await ReadAsync(created)).GetProperty("token").GetString()!;
        using var mcp = McpClientFor(rawToken);

        var providersResult = await CallTool(mcp, "list_providers",
            new { q = "MCP Provider" });
        var providers = ToolPayload(providersResult);
        var provider = providers.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("MCP Provider", provider.GetProperty("name").GetString());
        var providerEnvironment = provider.GetProperty("environments")
            .EnumerateArray().Single();
        Assert.Equal(seeded.ProviderEnvironmentId,
            providerEnvironment.GetProperty("id").GetInt32());
        Assert.Equal(seeded.EnvironmentDefinitionId,
            providerEnvironment.GetProperty("environmentDefinitionId").GetInt32());
        Assert.Equal("MCP Env", providerEnvironment.GetProperty("name").GetString());

        var applicationResult = await CallTool(mcp, "get_application",
            new { id = catalog.ApplicationId });
        var application = ToolPayload(applicationResult);
        Assert.Equal("MCP App", application.GetProperty("name").GetString());
        Assert.Equal("1.0.0", application.GetProperty("versions")
            .EnumerateArray().Single().GetProperty("versionNumber").GetString());

        var projectResult = await CallTool(mcp, "get_project",
            new { id = catalog.ProjectId });
        var project = ToolPayload(projectResult);
        Assert.Equal("MCP Project", project.GetProperty("name").GetString());
        Assert.Equal("MCP App", project.GetProperty("applications")
            .EnumerateArray().Single().GetProperty("name").GetString());

        var testsResult = await CallTool(mcp, "list_reachability_tests",
            new { serverId = seeded.Id });
        var tests = ToolPayload(testsResult);
        var test = tests.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("example.com", test.GetProperty("hostname").GetString());
        Assert.Equal(443, test.GetProperty("port").GetInt32());
        Assert.Equal(seeded.Name, test.GetProperty("serverName").GetString());

        // offset pages the same ordered list: skipping the only match is empty.
        var pagedProviders = ToolPayload(await CallTool(mcp, "list_providers",
            new { q = "MCP Provider", limit = 1, offset = 1 }));
        Assert.Empty(pagedProviders.GetProperty("items").EnumerateArray());
        var firstPage = ToolPayload(await CallTool(mcp, "list_providers",
            new { q = "MCP Provider", limit = 1, offset = 0 }));
        Assert.Single(firstPage.GetProperty("items").EnumerateArray());

        var topologyResult = await CallTool(mcp, "get_topology",
            new { projectId = catalog.ProjectId });
        var topology = ToolPayload(topologyResult);
        var topologyServer = topology.GetProperty("providers").EnumerateArray()
            .SelectMany(x => x.GetProperty("environments").EnumerateArray())
            .SelectMany(x => x.GetProperty("servers").EnumerateArray())
            .Single(x => x.GetProperty("id").GetInt32() == seeded.Id);
        Assert.Equal(seeded.Name, topologyServer.GetProperty("name").GetString());

        var executionsResult = await CallTool(mcp, "list_executions",
            new { serverId = seeded.Id });
        Assert.True(executionsResult.GetProperty("isError").GetBoolean());

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            foreach (var action in new[]
                     {
                         "list_providers", "get_application", "get_project",
                         "list_reachability_tests", "get_topology"
                     })
            {
                var audit = await db.AuditEvents
                    .Where(x => x.Action == action)
                    .OrderByDescending(x => x.Id)
                    .FirstAsync();
                Assert.Equal("Ok", audit.Outcome);
            }

            var denied = await db.AuditEvents
                .Where(x => x.Action == "list_executions")
                .OrderByDescending(x => x.Id)
                .FirstAsync();
            Assert.Equal("Denied", denied.Outcome);
            Assert.Equal("forbidden", denied.ErrorCode);
            Assert.Equal(seeded.Id, denied.ServerId);
        }

        using var adminSession = await SessionClientAsync(
            "mcp.executions.admin", systemAdmin: true);
        var adminCreated = await SendAsync(adminSession, HttpMethod.Post,
            "/api/api-tokens",
            new { name = "executions admin", scopes = "mcp:read" });
        var adminToken = (await ReadAsync(adminCreated))
            .GetProperty("token").GetString()!;
        using var adminMcp = McpClientFor(adminToken);

        var adminResult = await CallTool(adminMcp, "list_executions",
            new { serverId = seeded.Id });
        Assert.False(
            adminResult.TryGetProperty("isError", out var isError) &&
            isError.GetBoolean());
    }

    private static JsonElement ToolPayload(JsonElement result) =>
        JsonDocument.Parse(result.GetProperty("content").EnumerateArray().Single()
            .GetProperty("text").GetString()!).RootElement;

    private static object InitializeBody(int id) => new
    {
        jsonrpc = "2.0",
        id,
        method = "initialize",
        @params = new
        {
            protocolVersion = "2025-11-25",
            capabilities = new { },
            clientInfo = new { name = "test", version = "1.0" }
        }
    };

    private HttpClient McpClientFor(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> McpAsync(HttpClient client, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);

        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            var data = text.Split('\n')
                .Where(line => line.StartsWith("data:", StringComparison.Ordinal))
                .Select(line => line["data:".Length..].Trim())
                .LastOrDefault() ?? "{}";
            return JsonDocument.Parse(data).RootElement.Clone();
        }

        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<SeededServer> SeedServerAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var provider = new Provider { Name = "MCP Provider" };
        var environment = new EnvironmentDefinition { Name = "MCP Env", Description = "" };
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
            Name = "mcp-server",
            IpAddress = "10.30.0.1",
            Hostname = "mcp.local"
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();
        db.ReachabilityTests.Add(new ReachabilityTest
        {
            ServerId = server.Id,
            Hostname = "example.com",
            Port = 443,
            Description = "MCP test"
        });
        await db.SaveChangesAsync();

        return new SeededServer(
            server.Id, server.Name, providerEnvironment.Id, environment.Id);
    }

    private async Task<SeededCatalog> SeedCatalogAsync(int serverId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var project = new Project { Name = "MCP Project", Description = "MCP project" };
        db.Projects.Add(project);
        var application = new Application
        {
            Name = "MCP App",
            Description = "",
            BasePath = "/mcp-app",
            ListeningOnPort = 8080
        };
        db.Applications.Add(application);
        await db.SaveChangesAsync();

        var version = new ApplicationVersion
        {
            ApplicationId = application.Id,
            VersionNumber = "1.0.0"
        };
        db.ApplicationVersions.Add(version);
        await db.SaveChangesAsync();

        db.ServerApplications.Add(new ServerApplication
        {
            ServerId = serverId,
            ApplicationVersionId = version.Id,
            ExposedPort = 8080,
            ContainerName = "mcp-app"
        });
        application.Projects.Add(project);
        await db.SaveChangesAsync();

        return new SeededCatalog(application.Id, project.Id);
    }

    private async Task<HttpClient> SessionClientAsync(
        string username, bool systemAdmin = false)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var user = await db.Users.SingleOrDefaultAsync(x => x.Username == username);
        if (user is null)
        {
            user = new User { Username = username, Name = "Test", Surname = "User" };
            db.Users.Add(user);
            await db.SaveChangesAsync();
        }

        if (systemAdmin)
        {
            var role = await db.Roles.SingleAsync(x => x.Name == "SystemAdmin");
            if (!await db.RoleUsers.AnyAsync(
                    x => x.RolesId == role.Id && x.UsersId == user.Id))
            {
                db.RoleUsers.Add(new RoleUser
                {
                    RolesId = role.Id,
                    UsersId = user.Id
                });
                await db.SaveChangesAsync();
            }
        }

        var sessions = scope.ServiceProvider.GetRequiredService<ISessionStore>();
        var sessionId = sessions.Create(new SessionData(
            username, "Test", "User", null,
            DateTimeOffset.UtcNow.AddHours(1), null, "csrf",
            systemAdmin ? ["SystemAdmin"] : []));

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
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode,
            await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private sealed record SeededServer(
        int Id,
        string Name,
        int ProviderEnvironmentId,
        int EnvironmentDefinitionId);

    private sealed record SeededCatalog(int ApplicationId, int ProjectId);

    private sealed record SeededActions(
        int DeploymentId,
        int ApplicationId,
        string ApplicationName,
        int CustomActionId,
        int TemplateActionId,
        int FreeActionId);

    [Fact]
    public async Task Mcp_action_requires_scope_and_agent_approval_then_runs()
    {
        var seeded = await SeedServerAsync();
        using var userSession = await SessionClientAsync("mcp.action");

        var operate = await SendAsync(userSession, HttpMethod.Post,
            "/api/api-tokens",
            new { name = "action", scopes = "mcp:read mcp:operate" });
        var operateDto = await ReadAsync(operate);
        var operateToken = operateDto.GetProperty("token").GetString()!;
        var operateTokenId = operateDto.GetProperty("id").GetInt32();
        using var mcp = McpClientFor(operateToken);

        var noConfirm = await CallTool(mcp, "run_reachability_tests",
            new { serverId = seeded.Id });
        Assert.True(noConfirm.GetProperty("isError").GetBoolean());

        var pending = await CallTool(mcp, "run_reachability_tests",
            new { serverId = seeded.Id, confirm = true });
        var pendingPayload = ToolPayload(pending);
        Assert.Equal("agent_approval_required",
            pendingPayload.GetProperty("status").GetString());
        var agentId = pendingPayload.GetProperty("agentId").GetInt32();

        var agentStatus = ToolPayload(
            await CallTool(mcp, "get_mcp_agent", new { }));
        Assert.Equal("Pending", agentStatus.GetProperty("status").GetString());
        Assert.Equal(agentId, agentStatus.GetProperty("id").GetInt32());

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var agent = await db.McpAgents
                .Include(x => x.User)
                .SingleAsync(x => x.Id == agentId);
            Assert.Equal("Pending", agent.Status);
            Assert.Equal("mcp.action", agent.User!.Username);
        }

        using (var foreign = await SessionClientAsync("mcp.action.foreign"))
        {
            var denied = await SendAsync(foreign, HttpMethod.Post,
                $"/api/mcp/agents/{agentId}/approve",
                new { permissions = Array.Empty<object>() });
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        }

        var emptyApprove = await SendAsync(userSession, HttpMethod.Post,
            $"/api/mcp/agents/{agentId}/approve",
            new { permissions = Array.Empty<object>() });
        Assert.Equal(
            HttpStatusCode.UnprocessableEntity, emptyApprove.StatusCode);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            Assert.Equal("Pending", await db.McpAgents
                .Where(x => x.Id == agentId)
                .Select(x => x.Status)
                .SingleAsync());
        }

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await mcp.GetAsync("/api/mcp/agents")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await mcp.PostAsync(
                $"/api/mcp/agents/{agentId}/approve", null)).StatusCode);

        int userId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            userId = await db.Users
                .Where(x => x.Username == "mcp.action")
                .Select(x => x.Id)
                .SingleAsync();
            var role = await db.Roles.SingleAsync(x => x.Name == "ServerOperator");
            var group = new Group { Name = "MCP operators " + Guid.NewGuid().ToString("N")[..8] };
            db.Groups.Add(group);
            await db.SaveChangesAsync();
            db.GroupUsers.Add(new GroupUser
            {
                GroupsId = group.Id,
                UsersId = userId
            });
            db.ProviderEnvironmentGroupRoles.Add(new ProviderEnvironmentGroupRole
            {
                ProviderEnvironmentId = seeded.ProviderEnvironmentId,
                GroupId = group.Id,
                RoleId = role.Id
            });
            await db.SaveChangesAsync();
        }

        var approved = await ApproveAgentAsync(
            userSession, agentId,
            [new { action = "reachability.run", environmentDefinitionId = seeded.EnvironmentDefinitionId }]);
        Assert.Equal("Approved", approved.GetProperty("status").GetString());
        Assert.Single(approved.GetProperty("permissions").EnumerateArray());

        var ownAgents = await ReadAsync(
            await userSession.GetAsync("/api/mcp/agents"));
        var ownAgent = ownAgents.EnumerateArray()
            .Single(x => x.GetProperty("id").GetInt32() == agentId);
        Assert.Equal("Approved", ownAgent.GetProperty("status").GetString());
        Assert.Equal("mcp.action", ownAgent.GetProperty("username").GetString());
        Assert.Single(ownAgent.GetProperty("permissions").EnumerateArray());

        var run = await CallTool(mcp, "run_reachability_tests",
            new { serverId = seeded.Id, confirm = true });
        Assert.False(
            run.TryGetProperty("isError", out var isError) &&
            isError.GetBoolean());
        var payload = JsonDocument.Parse(
            run.GetProperty("content").EnumerateArray().Single()
                .GetProperty("text").GetString()!);
        Assert.True(payload.RootElement.GetProperty("ok").GetBoolean());
        Assert.Single(payload.RootElement.GetProperty("results").EnumerateArray());

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var audit = await db.AuditEvents
                .Where(x => x.Action == "run_reachability_tests")
                .OrderByDescending(x => x.Id)
                .FirstAsync();
            Assert.Equal("Ok", audit.Outcome);
            Assert.Equal(seeded.Id, audit.ServerId);
        }

        // Removing the permission produces one pending permission request.
        var cleared = await SendAsync(userSession, HttpMethod.Put,
            $"/api/mcp/agents/{agentId}/permissions",
            new { permissions = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);

        var explicitRequest = ToolPayload(
            await CallTool(mcp, "request_mcp_permission", new
            {
                action = "reachability.run",
                environmentDefinitionId = seeded.EnvironmentDefinitionId,
                reason = "test"
            }));
        Assert.Equal("Pending", explicitRequest.GetProperty("status").GetString());
        var requestId = explicitRequest.GetProperty("requestId").GetInt32();

        var missing = await CallTool(mcp, "run_reachability_tests",
            new { serverId = seeded.Id, confirm = true });
        var missingPayload = ToolPayload(missing);
        Assert.Equal("permission_required",
            missingPayload.GetProperty("status").GetString());
        Assert.Equal(requestId,
            missingPayload.GetProperty("permissionRequestId").GetInt32());

        var requests = await ReadAsync(
            await userSession.GetAsync("/api/mcp/permission-requests"));
        Assert.Contains(requests.EnumerateArray(), x =>
            x.GetProperty("id").GetInt32() == requestId &&
            x.GetProperty("status").GetString() == "Pending");

        var requestApproved = await SendAsync(userSession, HttpMethod.Post,
            $"/api/mcp/permission-requests/{requestId}/approve");
        Assert.Equal(HttpStatusCode.OK, requestApproved.StatusCode);

        var afterApprove = await CallTool(mcp, "run_reachability_tests",
            new { serverId = seeded.Id, confirm = true });
        Assert.False(
            afterApprove.TryGetProperty("isError", out var approvedError) &&
            approvedError.GetBoolean());

        // Denying a permission request does not grant anything.
        await SendAsync(userSession, HttpMethod.Put,
            $"/api/mcp/agents/{agentId}/permissions",
            new { permissions = Array.Empty<object>() });
        var denyRequest = await CallTool(mcp, "run_reachability_tests",
            new { serverId = seeded.Id, confirm = true });
        var denyId = ToolPayload(denyRequest)
            .GetProperty("permissionRequestId").GetInt32();
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(userSession, HttpMethod.Post,
                $"/api/mcp/permission-requests/{denyId}/deny")).StatusCode);
        var afterDeny = await CallTool(mcp, "run_reachability_tests",
            new { serverId = seeded.Id, confirm = true });
        Assert.Equal("permission_required",
            ToolPayload(afterDeny).GetProperty("status").GetString());

        // Denying the agent revokes the personal token, even with a legacy grant.
        using var admin = await SessionClientAsync("mcp.admin", systemAdmin: true);
        await SendAsync(admin, HttpMethod.Post, "/api/mcp/grants",
            new
            {
                userId,
                action = "reachability.run",
                environmentDefinitionId = seeded.EnvironmentDefinitionId
            });
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(userSession, HttpMethod.Post,
                $"/api/mcp/agents/{agentId}/deny")).StatusCode);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var token = await db.ApiTokens.SingleAsync(x => x.Id == operateTokenId);
            Assert.NotNull(token.RevokedAt);
        }
        var deniedCall = await mcp.PostAsJsonAsync("/mcp", new
        {
            jsonrpc = "2.0",
            id = 99,
            method = "tools/call",
            @params = new
            {
                name = "run_reachability_tests",
                arguments = new { serverId = seeded.Id, confirm = true }
            }
        });
        Assert.Equal(HttpStatusCode.Unauthorized, deniedCall.StatusCode);

        var readOnly = await SendAsync(userSession, HttpMethod.Post,
            "/api/api-tokens",
            new { name = "read-only", scopes = "mcp:read" });
        var readOnlyToken = (await ReadAsync(readOnly)).GetProperty("token").GetString()!;
        using var readMcp = McpClientFor(readOnlyToken);
        var noScope = await CallTool(readMcp, "run_reachability_tests",
            new { serverId = seeded.Id, confirm = true });
        Assert.True(noScope.GetProperty("isError").GetBoolean());
    }

    [Fact]
    public async Task Mcp_runs_a_configured_application_action()
    {
        var seeded = await SeedServerAsync();
        var (deploymentId, actionId) = await SeedActionAsync(seeded.Id);
        using var userSession = await SessionClientAsync("mcp.actions.user");
        var created = await SendAsync(userSession, HttpMethod.Post,
            "/api/api-tokens",
            new { name = "actions", scopes = "mcp:read mcp:operate" });
        var rawToken = (await ReadAsync(created)).GetProperty("token").GetString()!;
        using var mcp = McpClientFor(rawToken);

        int userId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            userId = await db.Users
                .Where(x => x.Username == "mcp.actions.user")
                .Select(x => x.Id)
                .SingleAsync();
            var role = await db.Roles.SingleAsync(x => x.Name == "ServerOperator");
            var group = new Group
            {
                Name = "MCP action operators " + Guid.NewGuid().ToString("N")[..8]
            };
            db.Groups.Add(group);
            await db.SaveChangesAsync();
            db.GroupUsers.Add(new GroupUser
            {
                GroupsId = group.Id,
                UsersId = userId
            });
            db.ProviderEnvironmentGroupRoles.Add(new ProviderEnvironmentGroupRole
            {
                ProviderEnvironmentId = seeded.ProviderEnvironmentId,
                GroupId = group.Id,
                RoleId = role.Id
            });
            await db.SaveChangesAsync();
        }

        var idempotencyKey = "mcp-action-" + Guid.NewGuid().ToString("N");
        var pending = await CallTool(mcp, "run_application_action",
            new
            {
                serverApplicationId = deploymentId,
                actionId,
                confirm = true,
                idempotencyKey
            });
        var agentId = ToolPayload(pending).GetProperty("agentId").GetInt32();

        var approved = await ApproveAgentAsync(
            userSession, agentId,
            [new
            {
                action = "actions.run",
                environmentDefinitionId = seeded.EnvironmentDefinitionId
            }]);
        Assert.Equal("Approved", approved.GetProperty("status").GetString());

        var run = await CallTool(mcp, "run_application_action",
            new
            {
                serverApplicationId = deploymentId,
                actionId,
                confirm = true,
                idempotencyKey
            });
        Assert.False(
            run.TryGetProperty("isError", out var isError) &&
            isError.GetBoolean());
        var payload = JsonDocument.Parse(
            run.GetProperty("content").EnumerateArray().Single()
                .GetProperty("text").GetString()!);
        Assert.Equal(0, payload.RootElement.GetProperty("exitCode").GetInt32());

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var audit = await db.AuditEvents
                .Where(x => x.Action == "run_application_action")
                .OrderByDescending(x => x.Id)
                .FirstAsync();
            Assert.Equal("Ok", audit.Outcome);
            Assert.Equal(seeded.Id, audit.ServerId);
        }

        // A sudo action gets the stored password on stdin, never in the script.
        var (sudoDeploymentId, sudoActionId) =
            await SeedActionAsync(seeded.Id, requiresSudo: true);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var cipher = scope.ServiceProvider.GetRequiredService<CredentialCipher>();
            var (secret, version) = cipher.Encrypt("ssh-secret");
            var (sudoSecret, sudoVersion) = cipher.Encrypt("s3cr3t-sudo");
            var credential = new ServerCredential
            {
                Name = "sudo-" + Guid.NewGuid().ToString("N")[..8],
                Username = "deploy",
                AuthType = "Password",
                EncryptedSecret = secret,
                KeyVersion = version,
                EncryptedSudoSecret = sudoSecret,
                SudoKeyVersion = sudoVersion
            };
            db.ServerCredentials.Add(credential);
            await db.SaveChangesAsync();
            var server = await db.Servers.SingleAsync(x => x.Id == seeded.Id);
            server.CredentialId = credential.Id;
            await db.SaveChangesAsync();
        }

        var sudoRun = await CallTool(mcp, "run_application_action",
            new
            {
                serverApplicationId = sudoDeploymentId,
                actionId = sudoActionId,
                confirm = true,
                idempotencyKey = "mcp-sudo-" + Guid.NewGuid().ToString("N")
            });
        Assert.False(
            sudoRun.TryGetProperty("isError", out var sudoError) &&
            sudoError.GetBoolean());
        Assert.Contains("s3cr3t-sudo", _ssh.SudoPasswords);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var execution = await db.CommandExecutions
                .Where(x => x.Kind == "Action")
                .OrderByDescending(x => x.Id)
                .FirstAsync();
            Assert.True(execution.RequiresSudo);
            Assert.DoesNotContain("s3cr3t-sudo", execution.Script);
        }

        // A "Comando libero" action needs the custom command; it is rendered
        // into the audit row and fixed actions reject the parameter.
        var (freeDeploymentId, freeActionId) =
            await SeedFreeCommandActionAsync(seeded.Id);
        var freeRun = await CallTool(mcp, "run_application_action",
            new
            {
                serverApplicationId = freeDeploymentId,
                actionId = freeActionId,
                confirm = true,
                command = "echo custom",
                idempotencyKey = "mcp-free-" + Guid.NewGuid().ToString("N")
            });
        Assert.False(
            freeRun.TryGetProperty("isError", out var freeError) &&
            freeError.GetBoolean());
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var execution = await db.CommandExecutions
                .Where(x => x.Kind == "Action")
                .OrderByDescending(x => x.Id)
                .FirstAsync();
            Assert.Contains("echo custom", execution.Script);
        }

        int executionsBeforeMissing;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            executionsBeforeMissing = await db.CommandExecutions
                .CountAsync(x => x.Kind == "Action");
        }
        var missingCommand = await CallTool(mcp, "run_application_action",
            new
            {
                serverApplicationId = freeDeploymentId,
                actionId = freeActionId,
                confirm = true
            });
        Assert.True(missingCommand.GetProperty("isError").GetBoolean());
        Assert.Contains("obbligatorio", ToolErrorText(missingCommand));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            Assert.Equal(executionsBeforeMissing,
                await db.CommandExecutions.CountAsync(x => x.Kind == "Action"));
        }

        var forbiddenCommand = await CallTool(mcp, "run_application_action",
            new
            {
                serverApplicationId = deploymentId,
                actionId,
                confirm = true,
                command = "echo custom",
                idempotencyKey = "mcp-fixed-" + Guid.NewGuid().ToString("N")
            });
        Assert.True(forbiddenCommand.GetProperty("isError").GetBoolean());
        Assert.Contains("Comando libero", ToolErrorText(forbiddenCommand));
    }

    [Fact]
    public async Task Mcp_lists_application_actions()
    {
        var seeded = await SeedServerAsync();
        var app = await SeedApplicationActionsAsync(seeded.Id);

        using var session = await SessionClientAsync("mcp.app.actions.read");
        var created = await SendAsync(session, HttpMethod.Post,
            "/api/api-tokens",
            new { name = "app-actions", scopes = "mcp:read" });
        var rawToken = (await ReadAsync(created)).GetProperty("token").GetString()!;
        using var mcp = McpClientFor(rawToken);

        var result = await CallTool(mcp, "list_application_actions",
            new { serverApplicationId = app.DeploymentId });
        var text = result.GetProperty("content").EnumerateArray().Single()
            .GetProperty("text").GetString()!;
        Assert.DoesNotContain("script", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("customScript", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("parameterValuesJson", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hidden-script", text);
        Assert.DoesNotContain("hidden-param", text);

        var payload = JsonDocument.Parse(text).RootElement;
        Assert.Equal(app.ApplicationId, payload.GetProperty("applicationId").GetInt32());
        Assert.Equal(app.ApplicationName,
            payload.GetProperty("applicationName").GetString());

        var items = payload.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(3, items.Count);
        Assert.Equal(new[] { "Custom action", "Restart service", "Comando libero" },
            items.Select(x => x.GetProperty("label").GetString()).ToArray());
        Assert.Equal(new[] { 0, 1, 2 },
            items.Select(x => x.GetProperty("order").GetInt32()).ToArray());

        var custom = items.Single(x => x.GetProperty("id").GetInt32() == app.CustomActionId);
        Assert.Equal("Custom action", custom.GetProperty("label").GetString());
        Assert.False(custom.GetProperty("requiresConfirmation").GetBoolean());
        Assert.False(custom.GetProperty("requiresSudo").GetBoolean());
        Assert.Equal(JsonValueKind.Null,
            custom.GetProperty("commandTemplateName").ValueKind);
        Assert.False(custom.GetProperty("requiresCommand").GetBoolean());

        var templated = items.Single(
            x => x.GetProperty("id").GetInt32() == app.TemplateActionId);
        Assert.Equal("Restart", templated.GetProperty("commandTemplateName").GetString());
        Assert.True(templated.GetProperty("requiresSudo").GetBoolean());
        Assert.True(templated.GetProperty("requiresConfirmation").GetBoolean());
        Assert.False(templated.GetProperty("requiresCommand").GetBoolean());

        var free = items.Single(x => x.GetProperty("id").GetInt32() == app.FreeActionId);
        Assert.Equal("Comando libero",
            free.GetProperty("commandTemplateName").GetString());
        Assert.True(free.GetProperty("requiresCommand").GetBoolean());

        var filtered = ToolPayload(await CallTool(mcp, "list_application_actions",
            new { serverApplicationId = app.DeploymentId, q = "Restart" }));
        var filteredItems = filtered.GetProperty("items").EnumerateArray().ToList();
        Assert.Single(filteredItems);
        Assert.Equal("Restart service",
            filteredItems[0].GetProperty("label").GetString());

        var limited = ToolPayload(await CallTool(mcp, "list_application_actions",
            new { serverApplicationId = app.DeploymentId, limit = 1 }));
        Assert.Single(limited.GetProperty("items").EnumerateArray());

        var missing = await CallTool(mcp, "list_application_actions",
            new { serverApplicationId = 999999 });
        Assert.True(missing.GetProperty("isError").GetBoolean());
        Assert.Contains("non trovato", ToolErrorText(missing));
    }

    [Fact]
    public async Task Mcp_permissions_follow_the_user()
    {
        var seeded = await SeedServerAsync();
        var (deploymentId, actionId) = await SeedActionAsync(seeded.Id);
        using var userSession = await SessionClientAsync("mcp.permissions.user");
        var created = await SendAsync(userSession, HttpMethod.Post,
            "/api/api-tokens",
            new { name = "permissions", scopes = "mcp:read mcp:operate" });
        var rawToken = (await ReadAsync(created)).GetProperty("token").GetString()!;
        using var mcp = McpClientFor(rawToken);

        int userId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            userId = await db.Users
                .Where(x => x.Username == "mcp.permissions.user")
                .Select(x => x.Id)
                .SingleAsync();
        }

        var pending = await CallTool(mcp, "run_application_action",
            new
            {
                serverApplicationId = deploymentId,
                actionId,
                confirm = true,
                idempotencyKey = "mcp-perm-" + Guid.NewGuid().ToString("N")
            });
        var agentId = ToolPayload(pending).GetProperty("agentId").GetInt32();
        var approved = await ApproveAgentAsync(
            userSession, agentId,
            [new
            {
                action = "actions.run",
                environmentDefinitionId = seeded.EnvironmentDefinitionId
            }]);
        Assert.Equal("Approved", approved.GetProperty("status").GetString());

        // Approved agent and permission, but no environment role yet.
        var noRole = await CallTool(mcp, "run_application_action",
            new
            {
                serverApplicationId = deploymentId,
                actionId,
                confirm = true,
                idempotencyKey = "mcp-perm-a-" + Guid.NewGuid().ToString("N")
            });
        Assert.True(noRole.GetProperty("isError").GetBoolean());
        Assert.Contains("ServerOperator", ToolErrorText(noRole));

        int permissionId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var role = await db.Roles.SingleAsync(x => x.Name == "ServerOperator");
            var group = new Group
            {
                Name = "MCP permission operators " +
                       Guid.NewGuid().ToString("N")[..8]
            };
            db.Groups.Add(group);
            await db.SaveChangesAsync();
            db.GroupUsers.Add(new GroupUser
            {
                GroupsId = group.Id,
                UsersId = userId
            });
            var permission = new ProviderEnvironmentGroupRole
            {
                ProviderEnvironmentId = seeded.ProviderEnvironmentId,
                GroupId = group.Id,
                RoleId = role.Id
            };
            db.ProviderEnvironmentGroupRoles.Add(permission);
            await db.SaveChangesAsync();
            permissionId = permission.Id;
        }

        var allowed = await CallTool(mcp, "run_application_action",
            new
            {
                serverApplicationId = deploymentId,
                actionId,
                confirm = true,
                idempotencyKey = "mcp-perm-b-" + Guid.NewGuid().ToString("N")
            });
        Assert.False(
            allowed.TryGetProperty("isError", out var allowedError) &&
            allowedError.GetBoolean());

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var permission = await db.ProviderEnvironmentGroupRoles
                .SingleAsync(x => x.Id == permissionId);
            db.ProviderEnvironmentGroupRoles.Remove(permission);
            await db.SaveChangesAsync();
        }

        var removedRole = await CallTool(mcp, "run_application_action",
            new
            {
                serverApplicationId = deploymentId,
                actionId,
                confirm = true,
                idempotencyKey = "mcp-perm-c-" + Guid.NewGuid().ToString("N")
            });
        Assert.True(removedRole.GetProperty("isError").GetBoolean());
        Assert.Contains("ServerOperator", ToolErrorText(removedRole));

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var user = await db.Users.SingleAsync(x => x.Id == userId);
            db.Users.Remove(user);
            await db.SaveChangesAsync();
        }

        var afterDelete = await mcp.PostAsJsonAsync("/mcp", InitializeBody(500));
        Assert.Equal(HttpStatusCode.Unauthorized, afterDelete.StatusCode);
    }



    [Fact]
    public async Task Mcp_lists_haproxy_inventory_filtered_by_environment()
    {
        var first = await SeedServerAsync();
        using var userSession = await SessionClientAsync("mcp.haproxy.read");
        var created = await SendAsync(userSession, HttpMethod.Post,
            "/api/api-tokens",
            new { name = "haproxy-read", scopes = "mcp:read" });
        var rawToken = (await ReadAsync(created)).GetProperty("token").GetString()!;
        using var mcp = McpClientFor(rawToken);

        int firstInstance;
        int secondInstance;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var user = await db.Users.SingleAsync(x => x.Username == "mcp.haproxy.read");
            var role = await db.Roles.SingleAsync(x => x.Name == "ServerOperator");
            var group = new Group
            {
                Name = "MCP HAProxy readers " + Guid.NewGuid().ToString("N")[..8]
            };
            db.Groups.Add(group);
            await db.SaveChangesAsync();
            db.GroupUsers.Add(new GroupUser { GroupsId = group.Id, UsersId = user.Id });
            db.ProviderEnvironmentGroupRoles.Add(new ProviderEnvironmentGroupRole
            {
                ProviderEnvironmentId = first.ProviderEnvironmentId,
                GroupId = group.Id,
                RoleId = role.Id
            });
            await db.SaveChangesAsync();

            var suffix = Guid.NewGuid().ToString("N")[..8];
            var secondProvider = new Provider { Name = "MCP Provider 2 " + suffix };
            var secondEnvironment = new EnvironmentDefinition
            {
                Name = "MCP Env 2 " + suffix,
                Description = ""
            };
            db.Providers.Add(secondProvider);
            db.EnvironmentDefinitions.Add(secondEnvironment);
            await db.SaveChangesAsync();
            var secondProviderEnvironment = new ProviderEnvironment
            {
                ProviderId = secondProvider.Id,
                EnvironmentDefinitionId = secondEnvironment.Id
            };
            db.ProviderEnvironments.Add(secondProviderEnvironment);
            await db.SaveChangesAsync();
            var secondServer = new Server
            {
                ProviderEnvironmentId = secondProviderEnvironment.Id,
                Name = "mcp-server-2-" + suffix,
                IpAddress = "10.30.0.2",
                Hostname = "mcp2.local"
            };
            db.Servers.Add(secondServer);
            await db.SaveChangesAsync();
            var second = new SeededServer(secondServer.Id, secondServer.Name,
                secondProviderEnvironment.Id, secondEnvironment.Id);

            var one = new HaproxyInstance
            {
                ServerId = first.Id,
                Name = "haproxy-read-" + Guid.NewGuid().ToString("N")[..8],
                BaseUrl = "http://127.0.0.1:1",
                Transport = "Direct",
                ApiVersion = "v3",
                MonitoringChoice = "Enabled"
            };
            var two = new HaproxyInstance
            {
                ServerId = second.Id,
                Name = "haproxy-hidden-" + Guid.NewGuid().ToString("N")[..8],
                BaseUrl = "http://127.0.0.1:1",
                Transport = "Direct",
                ApiVersion = "v3",
                MonitoringChoice = "Enabled"
            };
            db.HaproxyInstances.AddRange(one, two);
            await db.SaveChangesAsync();
            firstInstance = one.Id;
            secondInstance = two.Id;
            db.HaproxyRouteSnapshots.Add(new HaproxyRouteSnapshot
            {
                HaproxyInstanceId = one.Id,
                Frontend = "fe_read",
                Bind = ":443",
                Mode = "http",
                Host = "read.example",
                Path = "/",
                Backend = "be_read",
                CollectedAt = DateTime.UtcNow
            });
            db.HaproxyServerSnapshots.Add(new HaproxyServerSnapshot
            {
                HaproxyInstanceId = one.Id,
                Backend = "be_read",
                Server = "srv_read",
                Address = "10.0.0.1:8080",
                Status = "UP",
                Weight = 10,
                CollectedAt = DateTime.UtcNow
            });
            db.HaproxyCertificateSnapshots.Add(new HaproxyCertificateSnapshot
            {
                HaproxyInstanceId = one.Id,
                StorageName = "read.pem",
                Path = "/etc/haproxy/certs/read.pem",
                Domains = "read.example",
                Issuer = "Test CA",
                NotAfter = DateTime.UtcNow.AddDays(30),
                CollectedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var instances = ToolPayload(await CallTool(mcp, "list_haproxy_instances", new { }));
        var instanceItems = instances.GetProperty("items").EnumerateArray().ToList();
        Assert.Single(instanceItems);
        Assert.Equal(firstInstance,
            instanceItems[0].GetProperty("id").GetInt32());
        var instanceJson = instances.GetRawText();
        Assert.DoesNotContain("username", instanceJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", instanceJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("caPem", instanceJson, StringComparison.OrdinalIgnoreCase);

        var routes = ToolPayload(await CallTool(mcp, "list_haproxy_routes",
            new { instanceId = firstInstance }));
        Assert.Single(routes.GetProperty("items").EnumerateArray());
        var hiddenRoutes = await CallTool(mcp, "list_haproxy_routes",
            new { instanceId = secondInstance });
        Assert.True(hiddenRoutes.GetProperty("isError").GetBoolean());

        var servers = ToolPayload(await CallTool(mcp, "list_haproxy_servers",
            new { instanceId = firstInstance }));
        Assert.Single(servers.GetProperty("items").EnumerateArray());
        var metrics = ToolPayload(await CallTool(mcp, "get_haproxy_metrics",
            new { instanceId = firstInstance }));
        Assert.Equal(firstInstance, metrics.GetProperty("instanceId").GetInt32());
        var certificates = ToolPayload(await CallTool(mcp, "list_haproxy_certificates", new { }));
        var certificateItems = certificates.GetProperty("items").EnumerateArray().ToList();
        Assert.Single(certificateItems);
        Assert.Equal(firstInstance,
            certificateItems[0].GetProperty("instanceId").GetInt32());
    }

    [Fact]
    public async Task Mcp_sets_haproxy_server_state_with_agent_permission()
    {
        var seeded = await SeedServerAsync();
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        int instanceId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var instance = new HaproxyInstance
            {
                ServerId = seeded.Id,
                Name = "mcp-haproxy-" + Guid.NewGuid().ToString("N")[..8],
                BaseUrl = "http://127.0.0.1:1",
                Transport = "Direct",
                ApiVersion = "v3",
                Username = "admin",
                EncryptedPassword = "x",
                StatsBaseUrl = $"http://127.0.0.1:{port}",
                MonitoringChoice = "Enabled"
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            instanceId = instance.Id;
        }

        try
        {
            using var userSession = await SessionClientAsync("mcp.haproxy.user");
            var created = await SendAsync(userSession, HttpMethod.Post,
                "/api/api-tokens",
                new { name = "haproxy-state", scopes = "mcp:read mcp:operate" });
            var rawToken = (await ReadAsync(created)).GetProperty("token").GetString()!;
            using var mcp = McpClientFor(rawToken);

            var pending = await CallTool(mcp, "set_haproxy_server_state",
                new { instanceId, backend = "be_shop", server = "web01", action = "check-on", confirm = true });
            var agentId = ToolPayload(pending).GetProperty("agentId").GetInt32();
            var approved = await ApproveAgentAsync(
                userSession, agentId,
                [new
                {
                    action = "haproxy.server-state",
                    environmentDefinitionId = seeded.EnvironmentDefinitionId
                }]);
            Assert.Equal("Approved", approved.GetProperty("status").GetString());

            var noRole = await CallTool(mcp, "set_haproxy_server_state",
                new { instanceId, backend = "be_shop", server = "web01", action = "check-on", confirm = true });
            Assert.True(noRole.GetProperty("isError").GetBoolean());
            Assert.Contains("ServerOperator", ToolErrorText(noRole));

            int userId;
            using (var scope = _factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
                userId = await db.Users
                    .Where(x => x.Username == "mcp.haproxy.user")
                    .Select(x => x.Id)
                    .SingleAsync();
                var role = await db.Roles.SingleAsync(x => x.Name == "ServerOperator");
                var group = new Group
                {
                    Name = "MCP HAProxy operators " + Guid.NewGuid().ToString("N")[..8]
                };
                db.Groups.Add(group);
                await db.SaveChangesAsync();
                db.GroupUsers.Add(new GroupUser
                {
                    GroupsId = group.Id,
                    UsersId = userId
                });
                db.ProviderEnvironmentGroupRoles.Add(new ProviderEnvironmentGroupRole
                {
                    ProviderEnvironmentId = seeded.ProviderEnvironmentId,
                    GroupId = group.Id,
                    RoleId = role.Id
                });
                await db.SaveChangesAsync();
            }

            var answered = Task.Run(async () =>
            {
                var context = await listener.GetContextAsync();
                context.Response.Headers["Location"] =
                    $"http://127.0.0.1:{port}/;st=DONE";
                context.Response.StatusCode = 303;
                context.Response.Close();
            });

            var run = await CallTool(mcp, "set_haproxy_server_state",
                new { instanceId, backend = "be_shop", server = "web01", action = "check-on", confirm = true });
            await answered;
            Assert.False(
                run.TryGetProperty("isError", out var isError) &&
                isError.GetBoolean());

            using (var scope = _factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
                var audit = await db.AuditEvents.AsNoTracking()
                    .Where(x => x.Action == "haproxy.server-action" &&
                                x.TargetId == instanceId)
                    .OrderByDescending(x => x.Id)
                    .FirstAsync();
                Assert.Equal("Ok", audit.Outcome);
                Assert.Equal("AdminChange", audit.Kind);
            }
        }
        finally
        {
            listener.Stop();
            listener.Close();
        }
    }

    [Fact]
    public async Task Mcp_runs_a_configured_server_action()
    {
        var seeded = await SeedServerAsync();
        int actionId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var action = new ServerAction
            {
                Label = "Ping",
                Order = 0,
                CustomScript = "echo ok",
                ParameterValuesJson = "{}",
                RequiresConfirmation = true,
                RequiresSudo = false
            };
            db.ServerActions.Add(action);
            await db.SaveChangesAsync();
            actionId = action.Id;
        }

        using var userSession = await SessionClientAsync("mcp.server.actions.user");
        var created = await SendAsync(userSession, HttpMethod.Post,
            "/api/api-tokens",
            new { name = "server-actions", scopes = "mcp:read mcp:operate" });
        var rawToken = (await ReadAsync(created)).GetProperty("token").GetString()!;
        using var mcp = McpClientFor(rawToken);

        int userId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            userId = await db.Users
                .Where(x => x.Username == "mcp.server.actions.user")
                .Select(x => x.Id)
                .SingleAsync();
            var role = await db.Roles.SingleAsync(x => x.Name == "ServerOperator");
            var group = new Group
            {
                Name = "MCP server action operators " +
                       Guid.NewGuid().ToString("N")[..8]
            };
            db.Groups.Add(group);
            await db.SaveChangesAsync();
            db.GroupUsers.Add(new GroupUser
            {
                GroupsId = group.Id,
                UsersId = userId
            });
            db.ProviderEnvironmentGroupRoles.Add(new ProviderEnvironmentGroupRole
            {
                ProviderEnvironmentId = seeded.ProviderEnvironmentId,
                GroupId = group.Id,
                RoleId = role.Id
            });
            await db.SaveChangesAsync();
        }

        // The read-only listing does not need an approved agent.
        var listed = await CallTool(mcp, "list_server_actions", new { q = "Ping" });
        var listedAction = ToolPayload(listed).GetProperty("items")
            .EnumerateArray()
            .Single(x => x.GetProperty("id").GetInt32() == actionId);
        Assert.True(listedAction.GetProperty("requiresConfirmation").GetBoolean());

        var idempotencyKey = "mcp-server-action-" + Guid.NewGuid().ToString("N");
        var pending = await CallTool(mcp, "run_server_action",
            new
            {
                serverId = seeded.Id,
                actionId,
                confirm = true,
                idempotencyKey
            });
        var agentId = ToolPayload(pending).GetProperty("agentId").GetInt32();

        var approved = await ApproveAgentAsync(
            userSession, agentId,
            [new
            {
                action = "actions.run",
                environmentDefinitionId = seeded.EnvironmentDefinitionId
            }]);
        Assert.Equal("Approved", approved.GetProperty("status").GetString());

        var run = await CallTool(mcp, "run_server_action",
            new
            {
                serverId = seeded.Id,
                actionId,
                confirm = true,
                idempotencyKey
            });
        Assert.False(
            run.TryGetProperty("isError", out var isError) &&
            isError.GetBoolean());
        var payload = JsonDocument.Parse(
            run.GetProperty("content").EnumerateArray().Single()
                .GetProperty("text").GetString()!);
        Assert.Equal(0, payload.RootElement.GetProperty("exitCode").GetInt32());

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var audit = await db.AuditEvents
                .Where(x => x.Action == "run_server_action")
                .OrderByDescending(x => x.Id)
                .FirstAsync();
            Assert.Equal("Ok", audit.Outcome);
            Assert.Equal(seeded.Id, audit.ServerId);
        }
    }


    private static int FreePort()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task<JsonElement> ApproveAgentAsync(
        HttpClient session,
        int agentId,
        object[] permissions)
    {
        var response = await SendAsync(session, HttpMethod.Post,
            $"/api/mcp/agents/{agentId}/approve", new { permissions });
        return await ReadAsync(response);
    }

    [Fact]
    public async Task Mcp_read_token_cannot_run_the_server_action()
    {
        var seeded = await SeedServerAsync();
        using var session = await SessionClientAsync("mcp.readonly.actions");
        var created = await SendAsync(session, HttpMethod.Post, "/api/api-tokens",
            new { name = "read only", scopes = "mcp:read" });
        var rawToken = (await ReadAsync(created)).GetProperty("token").GetString()!;
        using var mcp = McpClientFor(rawToken);

        var actionId = await SeedServerActionAsync();
        var denied = await CallTool(mcp, "run_server_action",
            new { serverId = seeded.Id, actionId, confirm = true });
        Assert.True(denied.GetProperty("isError").GetBoolean());
        Assert.Contains("mcp:operate", ToolErrorText(denied));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var audit = await db.AuditEvents
            .Where(x => x.Action == "run_server_action")
            .OrderByDescending(x => x.Id)
            .FirstAsync();
        Assert.Equal("Denied", audit.Outcome);
        Assert.Equal("missing_scope", audit.ErrorCode);
        Assert.Equal(0, await db.CommandExecutions.CountAsync(x => x.Kind == "Action"));
    }

    private async Task<int> SeedServerActionAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var template = new CommandTemplate
        {
            Name = "Readonly probe",
            Description = "",
            Script = "uptime",
            RequiresSudo = false
        };
        db.CommandTemplates.Add(template);
        await db.SaveChangesAsync();
        var action = new ServerAction
        {
            Label = "Readonly probe",
            Order = 0,
            CommandTemplateId = template.Id,
            ParameterValuesJson = "{}",
            RequiresConfirmation = false,
            RequiresSudo = false
        };
        db.ServerActions.Add(action);
        await db.SaveChangesAsync();
        return action.Id;
    }

    private static string ToolErrorText(JsonElement result) =>
        result.GetProperty("content").EnumerateArray().Single()
            .GetProperty("text").GetString() ?? "";

    private async Task<(int DeploymentId, int ActionId)> SeedActionAsync(
        int serverId, bool requiresSudo = false)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var application = new Application
        {
            Name = "MCP Action App " + Guid.NewGuid().ToString("N")[..8],
            Description = "",
            BasePath = "/mcp-action",
            ListeningOnPort = 8080
        };
        db.Applications.Add(application);
        await db.SaveChangesAsync();

        var version = new ApplicationVersion
        {
            ApplicationId = application.Id,
            VersionNumber = "1.0.0"
        };
        db.ApplicationVersions.Add(version);
        await db.SaveChangesAsync();

        var deploy = new ServerApplication
        {
            ServerId = serverId,
            ApplicationVersionId = version.Id,
            ExposedPort = 8080
        };
        db.ServerApplications.Add(deploy);
        await db.SaveChangesAsync();

        var action = new ApplicationAction
        {
            ApplicationId = application.Id,
            Label = "Ping",
            Order = 0,
            CustomScript = "echo ok",
            ParameterValuesJson = "{}",
            RequiresConfirmation = true,
            RequiresSudo = requiresSudo
        };
        db.ApplicationActions.Add(action);
        await db.SaveChangesAsync();
        return (deploy.Id, action.Id);
    }

    private async Task<SeededActions> SeedApplicationActionsAsync(int serverId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var application = new Application
        {
            Name = "MCP Actions App " + Guid.NewGuid().ToString("N")[..8],
            Description = "",
            BasePath = "/mcp-actions",
            ListeningOnPort = 8080
        };
        db.Applications.Add(application);
        await db.SaveChangesAsync();

        var version = new ApplicationVersion
        {
            ApplicationId = application.Id,
            VersionNumber = "1.0.0"
        };
        db.ApplicationVersions.Add(version);
        await db.SaveChangesAsync();

        var deploy = new ServerApplication
        {
            ServerId = serverId,
            ApplicationVersionId = version.Id,
            ExposedPort = 8080
        };
        db.ServerApplications.Add(deploy);

        var restartTemplate = new CommandTemplate
        {
            Name = "Restart",
            Description = "",
            Script = "systemctl restart {{ApplicationName}}",
            RequiresSudo = true
        };
        var freeTemplate = new CommandTemplate
        {
            Name = "Comando libero",
            Description = "",
            Script = "sh -c {{cmd}}",
            RequiresSudo = false
        };
        db.CommandTemplates.AddRange(restartTemplate, freeTemplate);
        await db.SaveChangesAsync();

        var custom = new ApplicationAction
        {
            ApplicationId = application.Id,
            Label = "Custom action",
            Order = 0,
            CustomScript = "echo hidden-script",
            ParameterValuesJson = "{\"secret\":\"hidden-param\"}",
            RequiresConfirmation = false,
            RequiresSudo = false
        };
        var templated = new ApplicationAction
        {
            ApplicationId = application.Id,
            Label = "Restart service",
            Order = 1,
            CommandTemplateId = restartTemplate.Id,
            ParameterValuesJson = "{}",
            RequiresConfirmation = true,
            RequiresSudo = false
        };
        var free = new ApplicationAction
        {
            ApplicationId = application.Id,
            Label = "Comando libero",
            Order = 2,
            CommandTemplateId = freeTemplate.Id,
            ParameterValuesJson = "{}",
            RequiresConfirmation = true
        };
        db.ApplicationActions.AddRange(custom, templated, free);
        await db.SaveChangesAsync();

        return new SeededActions(
            deploy.Id,
            application.Id,
            application.Name,
            custom.Id,
            templated.Id,
            free.Id);
    }

    private async Task<(int DeploymentId, int ActionId)> SeedFreeCommandActionAsync(
        int serverId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var application = new Application
        {
            Name = "MCP Free App " + Guid.NewGuid().ToString("N")[..8],
            Description = "",
            BasePath = "/mcp-free",
            ListeningOnPort = 8080
        };
        db.Applications.Add(application);
        await db.SaveChangesAsync();

        var version = new ApplicationVersion
        {
            ApplicationId = application.Id,
            VersionNumber = "1.0.0"
        };
        db.ApplicationVersions.Add(version);
        await db.SaveChangesAsync();

        var deploy = new ServerApplication
        {
            ServerId = serverId,
            ApplicationVersionId = version.Id,
            ExposedPort = 8080
        };
        db.ServerApplications.Add(deploy);
        await db.SaveChangesAsync();

        var template = new CommandTemplate
        {
            Name = "Comando libero",
            Description = "",
            Script = "sh -c {{cmd}}",
            RequiresSudo = false
        };
        db.CommandTemplates.Add(template);
        await db.SaveChangesAsync();

        var action = new ApplicationAction
        {
            ApplicationId = application.Id,
            Label = "Comando libero",
            Order = 0,
            CommandTemplateId = template.Id,
            ParameterValuesJson = "{\"cmd\":\"echo default\"}",
            RequiresConfirmation = true
        };
        db.ApplicationActions.Add(action);
        await db.SaveChangesAsync();
        return (deploy.Id, action.Id);
    }

    private static async Task<JsonElement> CallTool(
        HttpClient client, string name, object arguments)
    {
        var response = await McpAsync(client, new
        {
            jsonrpc = "2.0",
            id = 10,
            method = "tools/call",
            @params = new { name, arguments }
        });
        return response.GetProperty("result");
    }

    private sealed class FakeSsh : ISshConnector
    {
        public List<string?> SudoPasswords { get; } = [];

        public Task<ISshSession> ConnectAsync(
            Server server, CancellationToken ct) =>
            Task.FromResult<ISshSession>(new Session(SudoPasswords));

        public Task<IFileTransferSession> OpenSftpAsync(
            Server server,
            ServerCredential credential,
            int port,
            CancellationToken ct) =>
            throw new NotSupportedException();

        private sealed class Session(List<string?> sudoPasswords) : ISshSession
        {
            public Task<SshCommandResult> RunAsync(
                string script, TimeSpan timeout, CancellationToken ct) =>
                Task.FromResult(new SshCommandResult(0, ""));

            public Task<SshCommandResult> RunSudoAsync(
                string script,
                string? password,
                TimeSpan timeout,
                CancellationToken ct)
            {
                sudoPasswords.Add(password);
                return Task.FromResult(new SshCommandResult(0, "sudo ok"));
            }

            public Task<IShellSession> OpenShellAsync(
                uint columns, uint rows, CancellationToken ct) =>
                throw new NotSupportedException();

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
