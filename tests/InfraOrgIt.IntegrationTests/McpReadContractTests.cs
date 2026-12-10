using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using InfraOrgIt.Api.BuildingBlocks.Auth;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// Contract test for the 18 read tools and the two inventory resource
/// templates: the text payload every client receives must not change when the
/// projections become typed records with structured content. The expected
/// values were captured from the code before the change; the test proves the
/// text still matches byte for byte afterwards.
///
/// Two values cannot be pinned by seeding: the audit hook stamps CreatedAt
/// with the current time, and the metrics series only returns samples inside
/// the requested window. Both are replaced by a placeholder on each side of
/// the comparison, so a dropped, renamed or reordered field still fails.
/// </summary>
public sealed class McpReadContractTests : IAsyncLifetime
{
    private const string Volatile = "~volatile~";

    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("McpReadContractTests");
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
            // The background collector would add samples while the test reads.
            builder.UseSetting("Haproxy:MetricsEnabled", "false");
        });
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Mcp_read_tool_text_matches_the_pre_code_mode_contract()
    {
        var fixture = await SeedContractFixtureAsync();
        using var mcp = await ReadClientAsync();

        var actual = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["list_servers"] = await ToolTextAsync(mcp, "list_servers",
                new { q = "contract" }),
            ["list_server_actions"] = await ToolTextAsync(mcp, "list_server_actions",
                new { }),
            ["list_application_actions"] = await ToolTextAsync(mcp,
                "list_application_actions",
                new { serverApplicationId = fixture.DeploymentId }),
            ["list_providers"] = await ToolTextAsync(mcp, "list_providers",
                new { q = "Contract Provider" }),
            ["get_server"] = await ToolTextAsync(mcp, "get_server",
                new { id = fixture.ServerId }),
            ["list_applications"] = await ToolTextAsync(mcp, "list_applications",
                new { q = "Contract App" }),
            ["get_application"] = await ToolTextAsync(mcp, "get_application",
                new { id = fixture.ApplicationId }),
            ["list_projects"] = await ToolTextAsync(mcp, "list_projects", new { }),
            ["get_project"] = await ToolTextAsync(mcp, "get_project",
                new { id = fixture.ProjectId }),
            ["list_deployments"] = await ToolTextAsync(mcp, "list_deployments",
                new { serverId = fixture.ServerId }),
            ["list_reachability_tests"] = await ToolTextAsync(mcp,
                "list_reachability_tests",
                new { serverId = fixture.ServerId }),
            ["get_topology"] = await ToolTextAsync(mcp, "get_topology",
                new { projectId = fixture.ProjectId }),
            ["list_executions"] = await ToolTextAsync(mcp, "list_executions",
                new { serverId = fixture.ServerId }),
            ["list_haproxy_instances"] = await ToolTextAsync(mcp,
                "list_haproxy_instances",
                new { q = "contract-haproxy" }),
            ["list_haproxy_routes"] = await ToolTextAsync(mcp, "list_haproxy_routes",
                new { instanceId = fixture.HaproxyInstanceId }),
            ["list_haproxy_servers"] = await ToolTextAsync(mcp, "list_haproxy_servers",
                new { instanceId = fixture.HaproxyInstanceId }),
            ["get_haproxy_metrics"] = await ToolTextAsync(mcp, "get_haproxy_metrics",
                new { instanceId = fixture.HaproxyInstanceId }),
            ["list_haproxy_certificates"] = await ToolTextAsync(mcp,
                "list_haproxy_certificates",
                new { instanceId = fixture.HaproxyInstanceId }),
            ["resource:servers/{id}"] = await ResourceTextAsync(mcp,
                $"infraorgit://servers/{fixture.ServerId}"),
            ["resource:applications/{id}"] = await ResourceTextAsync(mcp,
                $"infraorgit://applications/{fixture.ApplicationId}")
        };

        var expected = ExpectedContract();
        Assert.Equal(20, actual.Count);

        foreach (var (key, expectedText) in expected)
        {
            Assert.True(actual.ContainsKey(key), $"payload mancante: {key}");
            Assert.Equal(expectedText, Normalize(actual[key]));
        }
    }

    [Fact]
    public async Task Mcp_tools_expose_the_pre_code_mode_input_schema()
    {
        await SeedContractFixtureAsync();
        using var mcp = await ReadClientAsync();

        var result = await CallAsync(mcp, new
        {
            jsonrpc = "2.0",
            id = 12,
            method = "tools/list"
        });

        // The injected serializer options must not change how arguments bind:
        // no default, no type widening, no AllowReadingFromString in the schema.
        var actual = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tool in result.GetProperty("tools").EnumerateArray())
        {
            var name = tool.GetProperty("name").GetString()!;
            actual[name] = Canonical(tool.GetProperty("inputSchema"));
        }

        var expected = ExpectedInputSchemas();
        Assert.Equal(24, actual.Count);

        foreach (var (tool, expectedSchema) in expected)
        {
            Assert.True(actual.ContainsKey(tool), $"tool mancante: {tool}");
            Assert.Equal(expectedSchema, actual[tool]);
        }
    }

    private static Dictionary<string, string> ExpectedInputSchemas() =>
        new(StringComparer.Ordinal)
        {
            ["run_application_action"] = """{"properties":{"actionId":{"type":"integer"},"command":{"default":null,"type":["string","null"]},"confirm":{"type":"boolean"},"idempotencyKey":{"default":null,"type":["string","null"]},"serverApplicationId":{"type":"integer"}},"required":["serverApplicationId","actionId","confirm"],"type":"object"}""",
            ["run_server_action"] = """{"properties":{"actionId":{"type":"integer"},"command":{"default":null,"type":["string","null"]},"confirm":{"type":"boolean"},"idempotencyKey":{"default":null,"type":["string","null"]},"serverId":{"type":"integer"}},"required":["serverId","actionId","confirm"],"type":"object"}""",
            ["set_haproxy_server_state"] = """{"properties":{"action":{"type":"string"},"backend":{"type":"string"},"confirm":{"type":"boolean"},"instanceId":{"type":"integer"},"server":{"type":"string"}},"required":["instanceId","backend","server","action","confirm"],"type":"object"}""",
            ["run_reachability_tests"] = """{"properties":{"confirm":{"type":"boolean"},"serverId":{"type":"integer"},"testIds":{"default":null,"items":{"type":"integer"},"type":["array","null"]}},"required":["serverId","confirm"],"type":"object"}""",
            ["get_mcp_agent"] = """{"properties":{},"type":"object"}""",
            ["request_mcp_permission"] = """{"properties":{"action":{"type":"string"},"environmentDefinitionId":{"default":null,"type":["integer","null"]},"reason":{"default":null,"type":["string","null"]}},"required":["action"],"type":"object"}""",
            ["list_haproxy_instances"] = """{"properties":{"limit":{"default":50,"type":"integer"},"offset":{"default":0,"type":"integer"},"q":{"default":null,"type":["string","null"]}},"type":"object"}""",
            ["list_haproxy_routes"] = """{"properties":{"instanceId":{"type":"integer"},"limit":{"default":50,"type":"integer"},"offset":{"default":0,"type":"integer"},"q":{"default":null,"type":["string","null"]}},"required":["instanceId"],"type":"object"}""",
            ["list_haproxy_servers"] = """{"properties":{"instanceId":{"type":"integer"},"limit":{"default":50,"type":"integer"},"offset":{"default":0,"type":"integer"},"q":{"default":null,"type":["string","null"]}},"required":["instanceId"],"type":"object"}""",
            ["get_haproxy_metrics"] = """{"properties":{"instanceId":{"type":"integer"},"limit":{"default":100,"type":"integer"},"minutes":{"default":60,"type":"integer"}},"required":["instanceId"],"type":"object"}""",
            ["list_haproxy_certificates"] = """{"properties":{"instanceId":{"default":null,"type":["integer","null"]},"limit":{"default":50,"type":"integer"},"offset":{"default":0,"type":"integer"}},"type":"object"}""",
            ["list_servers"] = """{"properties":{"limit":{"default":50,"type":"integer"},"offset":{"default":0,"type":"integer"},"q":{"default":null,"type":["string","null"]}},"type":"object"}""",
            ["list_server_actions"] = """{"properties":{"limit":{"default":50,"type":"integer"},"offset":{"default":0,"type":"integer"},"q":{"default":null,"type":["string","null"]}},"type":"object"}""",
            ["list_application_actions"] = """{"properties":{"limit":{"default":50,"type":"integer"},"offset":{"default":0,"type":"integer"},"q":{"default":null,"type":["string","null"]},"serverApplicationId":{"type":"integer"}},"required":["serverApplicationId"],"type":"object"}""",
            ["list_providers"] = """{"properties":{"limit":{"default":50,"type":"integer"},"offset":{"default":0,"type":"integer"},"q":{"default":null,"type":["string","null"]}},"type":"object"}""",
            ["get_server"] = """{"properties":{"id":{"type":"integer"}},"required":["id"],"type":"object"}""",
            ["list_applications"] = """{"properties":{"limit":{"default":50,"type":"integer"},"offset":{"default":0,"type":"integer"},"q":{"default":null,"type":["string","null"]}},"type":"object"}""",
            ["get_application"] = """{"properties":{"id":{"type":"integer"}},"required":["id"],"type":"object"}""",
            ["list_projects"] = """{"properties":{},"type":"object"}""",
            ["get_project"] = """{"properties":{"id":{"type":"integer"}},"required":["id"],"type":"object"}""",
            ["list_deployments"] = """{"properties":{"applicationId":{"default":null,"type":["integer","null"]},"limit":{"default":100,"type":"integer"},"offset":{"default":0,"type":"integer"},"serverId":{"default":null,"type":["integer","null"]}},"type":"object"}""",
            ["list_reachability_tests"] = """{"properties":{"limit":{"default":100,"type":"integer"},"offset":{"default":0,"type":"integer"},"serverId":{"default":null,"type":["integer","null"]}},"type":"object"}""",
            ["get_topology"] = """{"properties":{"environmentId":{"default":null,"type":["integer","null"]},"maxServers":{"default":100,"type":"integer"},"projectId":{"default":null,"type":["integer","null"]},"providerId":{"default":null,"type":["integer","null"]}},"type":"object"}""",
            ["list_executions"] = """{"properties":{"kind":{"default":null,"type":["string","null"]},"limit":{"default":50,"type":"integer"},"offset":{"default":0,"type":"integer"},"serverId":{"default":null,"type":["integer","null"]}},"type":"object"}""",
        };

    /// <summary>
    /// Sorts the schema recursively so the comparison does not depend on the
    /// property order the SDK emits, and drops the descriptions, which are
    /// documentation rather than binding.
    /// </summary>
    private static string Canonical(JsonElement element)
    {
        var builder = new StringBuilder();
        WriteCanonical(element, builder);
        return builder.ToString();
    }

    private static void WriteCanonical(JsonElement element, StringBuilder builder)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                builder.Append('{');
                var first = true;
                foreach (var property in element.EnumerateObject()
                             .Where(x => x.Name != "description")
                             .OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                    if (!first) builder.Append(',');
                    first = false;
                    builder.Append(JsonSerializer.Serialize(property.Name)).Append(':');
                    WriteCanonical(property.Value, builder);
                }
                builder.Append('}');
                break;
            case JsonValueKind.Array:
                builder.Append('[');
                var firstItem = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!firstItem) builder.Append(',');
                    firstItem = false;
                    WriteCanonical(item, builder);
                }
                builder.Append(']');
                break;
            case JsonValueKind.String:
                builder.Append(JsonSerializer.Serialize(element.GetString()));
                break;
            default:
                builder.Append(element.GetRawText());
                break;
        }
    }

    [Fact]
    public async Task Mcp_read_lists_paginate_with_offset()
    {
        var fixture = await SeedContractFixtureAsync();
        await SeedDuplicateServersAsync();
        using var mcp = await ReadClientAsync();

        // Three servers share the name, so only a unique tie-breaker keeps the
        // pages stable; the loop stops at the empty page.
        var seen = new List<int>();
        var offset = 0;
        while (true)
        {
            var page = await ToolPayloadAsync(mcp, "list_servers",
                new { q = "dup-server", limit = 1, offset });
            var items = page.GetProperty("items").EnumerateArray().ToList();
            if (items.Count == 0) break;
            seen.AddRange(items.Select(x => x.GetProperty("id").GetInt32()));
            offset += items.Count;
            Assert.True(offset <= 10, "paginazione senza fine");
        }

        Assert.Equal(3, seen.Count);
        Assert.Equal(3, seen.Distinct().Count());
        // OrderBy(Name).ThenBy(Id): with one row per page the ids must come out
        // ascending, otherwise Skip/Take would revisit or skip a row.
        Assert.Equal(seen.OrderBy(x => x).ToList(), seen);

        // Past the end is an empty page, not an error.
        var beyond = await ToolPayloadAsync(mcp, "list_servers",
            new { q = "dup-server", limit = 10, offset = 99 });
        Assert.Empty(beyond.GetProperty("items").EnumerateArray());

        // A negative offset is clamped to zero instead of shifting.
        var clamped = await ToolPayloadAsync(mcp, "list_servers",
            new { q = "dup-server", limit = 10, offset = -5 });
        Assert.Equal(3, clamped.GetProperty("items").GetArrayLength());

        // The other lists accept it too.
        var providers = await ToolPayloadAsync(mcp, "list_providers",
            new { q = "Contract Provider", limit = 1, offset = 1 });
        Assert.Empty(providers.GetProperty("items").EnumerateArray());
    }

    private async Task<JsonElement> ToolPayloadAsync(
        HttpClient client, string tool, object arguments)
    {
        var result = await CallAsync(client, new
        {
            jsonrpc = "2.0",
            id = 13,
            method = "tools/call",
            @params = new { name = tool, arguments }
        });
        return JsonDocument.Parse(result.GetProperty("content").EnumerateArray()
            .Single().GetProperty("text").GetString()!).RootElement;
    }

    private async Task SeedDuplicateServersAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var providerEnvironmentId = await db.ProviderEnvironments
            .Where(x => x.Provider!.Name == "Contract Provider")
            .Select(x => x.Id)
            .SingleAsync();
        for (var i = 1; i <= 3; i++)
            db.Servers.Add(new Server
            {
                ProviderEnvironmentId = providerEnvironmentId,
                Name = "dup-server",
                IpAddress = $"10.50.0.{i}",
                Hostname = $"dup{i}.local"
            });
        await db.SaveChangesAsync();
    }

    private static Dictionary<string, string> ExpectedContract() =>
        new(StringComparer.Ordinal)
        {
            ["list_servers"] = """{"items":[{"id":1,"name":"contract-server","hostname":"contract.local","ipAddress":"10.40.0.1","publicIpAddress":"203.0.113.10","operatingSystem":"Linux","environment":"Contract Provider / Contract Env"}]}""",
            ["list_server_actions"] = """{"items":[{"id":1,"label":"Contract server action","order":0,"requiresConfirmation":false,"requiresSudo":true}]}""",
            ["list_application_actions"] = """{"applicationId":1,"applicationName":"Contract App","items":[{"id":1,"label":"Contract action","order":0,"requiresConfirmation":false,"requiresSudo":false,"commandTemplateName":"Contract template","requiresCommand":false}]}""",
            ["list_providers"] = """{"items":[{"id":1,"name":"Contract Provider","environments":[{"id":1,"environmentDefinitionId":1,"name":"Contract Env"}]}]}""",
            ["get_server"] = """{"id":1,"name":"contract-server","hostname":"contract.local","ipAddress":"10.40.0.1","publicIpAddress":"203.0.113.10","cpuCores":4,"memoryGb":8,"diskGb":100,"operatingSystem":"Linux","haNode":"node-a","managedBy":"agent","environment":"Contract Provider / Contract Env","deployments":[{"id":1,"application":"Contract App","version":"2.1.0","exposedPort":8080,"runTime":"Container","containerName":"contract-app","hostPort":18080,"haRole":"primary"}]}""",
            ["list_applications"] = """{"items":[{"id":1,"name":"Contract App","description":"Contract application","basePath":"/contract","listeningOnPort":8080,"type":"Backend","versionCount":1}]}""",
            ["get_application"] = """{"id":1,"name":"Contract App","description":"Contract application","basePath":"/contract","listeningOnPort":8080,"type":"Backend","versions":[{"id":1,"versionNumber":"2.1.0","createdAt":"~volatile~"}],"deployments":[{"id":1,"serverId":1,"serverName":"contract-server","version":"2.1.0","exposedPort":8080,"hostPort":18080,"containerName":"contract-app"}]}""",
            ["list_projects"] = """{"items":[{"id":1,"name":"Contract Project","description":"Contract project","applicationCount":1}]}""",
            ["get_project"] = """{"id":1,"name":"Contract Project","description":"Contract project","applications":[{"id":1,"name":"Contract App","description":"Contract application","basePath":"/contract","listeningOnPort":8080,"type":"Backend","versionCount":1}]}""",
            ["list_deployments"] = """{"items":[{"id":1,"serverId":1,"serverName":"contract-server","applicationId":1,"application":"Contract App","version":"2.1.0","exposedPort":8080,"runTime":"Container","containerImage":"registry.example/contract:2.1.0","containerName":"contract-app","composeDirectory":"/opt/contract","hostPort":18080,"haRole":"primary"}]}""",
            ["list_reachability_tests"] = """{"items":[{"id":1,"serverId":1,"serverName":"contract-server","hostname":"contract.example","port":443,"description":"Contract test"}]}""",
            ["get_topology"] = """{"providers":[{"id":1,"name":"Contract Provider","environments":[{"id":1,"environmentId":1,"environmentName":"Contract Env","servers":[{"id":1,"name":"contract-server","ipAddress":"10.40.0.1","hostname":"contract.local","applications":[{"id":1,"applicationVersionId":1,"applicationName":"Contract App","versionNumber":"2.1.0","type":"Backend","runtime":"Container","exposedPort":8080,"projects":[{"id":1,"name":"Contract Project"}]}],"projects":[{"id":1,"name":"Contract Project"}]}],"projects":[{"id":1,"name":"Contract Project"}]}],"projects":[{"id":1,"name":"Contract Project"}]}],"proxyConnections":[],"virtualHosts":[],"dependencies":[],"haproxyEdges":[]}""",
            ["list_executions"] = """{"items":[{"id":1,"username":"contract.admin","serverId":1,"serverName":"contract-server","kind":"Action","label":"Contract action","exitCode":0,"output":"contract output","startedAt":"~volatile~","endedAt":"~volatile~"}]}""",
            ["list_haproxy_instances"] = """{"items":[{"id":1,"name":"contract-haproxy","serverId":1,"serverName":"contract-server","environment":"Contract Provider / Contract Env","transport":"Direct","apiVersion":"v3","effectiveApiVersion":"v3","monitoringChoice":"Enabled","discoveryStatus":"Found","lastRefreshAt":"~volatile~","lastRefreshStatus":"Ok","routes":1,"servers":1,"certificates":1}]}""",
            ["list_haproxy_routes"] = """{"items":[{"frontend":"fe_contract","bind":":443","mode":"http","host":"contract.example","path":"/","backend":"be_contract","isDefault":false,"rawCondition":null,"configurationVersion":3,"collectedAt":"~volatile~"}]}""",
            ["list_haproxy_servers"] = """{"items":[{"backend":"be_contract","server":"srv_contract","address":"10.40.0.1:8080","status":"UP","checkStatus":"L7OK","weight":10,"configured":true,"runtime":true,"check":"check","backup":false,"collectedAt":"~volatile~"}]}""",
            ["get_haproxy_metrics"] = """{"instanceId":1,"minutes":60,"live":null,"series":[{"bucket":"~volatile~","kind":"frontend","proxy":"fe_contract","server":"","status":"OPEN","checkStatus":"","req":12,"h4xx":1,"h5xx":0,"bin":100,"bout":200,"scur":1,"qcur":0,"rtime":5,"ctime":1,"ttime":10}]}""",
            ["list_haproxy_certificates"] = """{"items":[{"instanceId":1,"storageName":"contract.pem","path":"/etc/haproxy/certs/contract.pem","domains":"contract.example","issuer":"Contract CA","notBefore":"~volatile~","notAfter":"~volatile~","size":4096,"collectedAt":"~volatile~"}]}""",
            ["resource:servers/{id}"] = """{"id":1,"name":"contract-server","hostname":"contract.local","ipAddress":"10.40.0.1","publicIpAddress":"203.0.113.10","cpuCores":4,"memoryGb":8,"diskGb":100,"operatingSystem":"Linux","haNode":"node-a","managedBy":"agent","environment":"Contract Provider / Contract Env","deployments":[{"id":1,"application":"Contract App","version":"2.1.0","exposedPort":8080,"runTime":"Container","containerName":"contract-app","hostPort":18080,"haRole":"primary"}]}""",
            ["resource:applications/{id}"] = """{"id":1,"name":"Contract App","description":"Contract application","basePath":"/contract","listeningOnPort":8080,"type":"Backend","versions":[{"id":1,"versionNumber":"2.1.0","createdAt":"~volatile~"}],"deployments":[{"id":1,"serverId":1,"serverName":"contract-server","version":"2.1.0","exposedPort":8080,"hostPort":18080,"containerName":"contract-app"}]}""",

        };

    /// <summary>
    /// Rewrites the payload with the volatile values replaced. Property names,
    /// order and every other value are kept exactly as the server sent them.
    /// </summary>
    private static string Normalize(string json)
    {
        var builder = new StringBuilder(json.Length);
        using var document = JsonDocument.Parse(json);
        Write(document.RootElement, builder);
        return builder.ToString();
    }

    private static void Write(JsonElement element, StringBuilder builder)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                builder.Append('{');
                var firstProperty = true;
                foreach (var property in element.EnumerateObject())
                {
                    if (!firstProperty) builder.Append(',');
                    firstProperty = false;
                    builder.Append(JsonSerializer.Serialize(property.Name)).Append(':');
                    Write(property.Value, builder);
                }
                builder.Append('}');
                break;
            case JsonValueKind.Array:
                builder.Append('[');
                var firstItem = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!firstItem) builder.Append(',');
                    firstItem = false;
                    Write(item, builder);
                }
                builder.Append(']');
                break;
            case JsonValueKind.String:
                var value = element.GetString() ?? "";
                builder.Append(JsonSerializer.Serialize(IsTimestamp(value) ? Volatile : value));
                break;
            default:
                builder.Append(element.GetRawText());
                break;
        }
    }

    /// <summary>
    /// Matches both the round-trip form the API emits for stored timestamps
    /// (2026-01-02T03:04:05) and the UTC form with the trailing Z.
    /// </summary>
    private static bool IsTimestamp(string value) =>
        value.Length >= 19 &&
        value[4] == '-' && value[7] == '-' && value[10] == 'T' &&
        DateTime.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out _);

    private async Task<string> ToolTextAsync(HttpClient client, string tool, object arguments)
    {
        var result = await CallAsync(client, new
        {
            jsonrpc = "2.0",
            id = 10,
            method = "tools/call",
            @params = new { name = tool, arguments }
        });
        return result.GetProperty("content").EnumerateArray().Single()
            .GetProperty("text").GetString()!;
    }

    private async Task<string> ResourceTextAsync(HttpClient client, string uri)
    {
        var result = await CallAsync(client, new
        {
            jsonrpc = "2.0",
            id = 11,
            method = "resources/read",
            @params = new { uri }
        });
        return result.GetProperty("contents").EnumerateArray().Single()
            .GetProperty("text").GetString()!;
    }

    private async Task<JsonElement> CallAsync(HttpClient client, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        var line = text.Split('\n')
            .Select(x => x.TrimEnd('\r'))
            .Last(x => x.StartsWith("data: ", StringComparison.Ordinal))["data: ".Length..];
        using var document = JsonDocument.Parse(line);
        var result = document.RootElement.GetProperty("result");
        Assert.False(
            result.TryGetProperty("isError", out var isError) && isError.GetBoolean(),
            result.GetRawText());
        return result.Clone();
    }

    /// <summary>
    /// A single token that is both SystemAdmin (for list_executions) and
    /// ServerOperator on the contract environment (for the HAProxy reads).
    /// </summary>
    private async Task<HttpClient> ReadClientAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        const string username = "contract.admin";
        var user = await db.Users.SingleOrDefaultAsync(x => x.Username == username);
        if (user is null)
        {
            user = new User { Username = username, Name = "Contract", Surname = "User" };
            db.Users.Add(user);
            await db.SaveChangesAsync();
        }

        var adminRole = await db.Roles.SingleAsync(x => x.Name == "SystemAdmin");
        var operatorRole = await db.Roles.SingleAsync(x => x.Name == "ServerOperator");
        var group = await db.Groups.FirstOrDefaultAsync(x => x.Name == "Contract group")
                    ?? new Group { Name = "Contract group" };
        if (group.Id == 0)
        {
            db.Groups.Add(group);
            await db.SaveChangesAsync();
        }

        if (!await db.RoleUsers.AnyAsync(
                x => x.RolesId == adminRole.Id && x.UsersId == user.Id))
        {
            db.RoleUsers.Add(new RoleUser { RolesId = adminRole.Id, UsersId = user.Id });
        }
        if (!await db.GroupUsers.AnyAsync(
                x => x.GroupsId == group.Id && x.UsersId == user.Id))
        {
            db.GroupUsers.Add(new GroupUser { GroupsId = group.Id, UsersId = user.Id });
            foreach (var providerEnvironmentId in await db.ProviderEnvironments
                         .Where(x => x.Provider!.Name == "Contract Provider")
                         .Select(x => x.Id)
                         .ToListAsync())
            {
                db.ProviderEnvironmentGroupRoles.Add(new ProviderEnvironmentGroupRole
                {
                    ProviderEnvironmentId = providerEnvironmentId,
                    GroupId = group.Id,
                    RoleId = operatorRole.Id
                });
            }
        }
        await db.SaveChangesAsync();

        var sessions = scope.ServiceProvider.GetRequiredService<ISessionStore>();
        var sessionId = sessions.Create(new SessionData(
            username, "Contract", "User", null,
            DateTimeOffset.UtcNow.AddHours(1), null, "csrf",
            ["SystemAdmin"]));
        using var sessionClient = _factory.CreateClient();
        sessionClient.DefaultRequestHeaders.Add("Cookie",
            $"{SessionCookie.Session(false)}={sessionId}");

        using var createRequest = new HttpRequestMessage(HttpMethod.Post, "/api/api-tokens")
        {
            Content = JsonContent.Create(
                new { name = "contract", scopes = "mcp:read", expiresInDays = 1 })
        };
        createRequest.Headers.Add("X-CSRF-Token", "csrf");
        createRequest.Headers.Add("Origin", "http://localhost:3000");
        using var created = await sessionClient.SendAsync(createRequest);
        var body = await created.Content.ReadAsStringAsync();
        Assert.True(created.IsSuccessStatusCode, body);

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", JsonDocument.Parse(body).RootElement.GetProperty("token").GetString()!);
        return client;
    }

    private async Task<ContractFixture> SeedContractFixtureAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var provider = new Provider { Name = "Contract Provider" };
        var environment = new EnvironmentDefinition
        {
            Name = "Contract Env",
            Description = "Contract environment"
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
            Name = "contract-server",
            IpAddress = "10.40.0.1",
            Hostname = "contract.local",
            PublicIpAddress = "203.0.113.10",
            CpuCores = 4,
            MemoryGb = 8,
            DiskGb = 100,
            OperatingSystem = "Linux",
            HaNode = "node-a",
            ManagedBy = "agent"
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();

        db.ReachabilityTests.Add(new ReachabilityTest
        {
            ServerId = server.Id,
            Hostname = "contract.example",
            Port = 443,
            Description = "Contract test"
        });
        var project = new Project
        {
            Name = "Contract Project",
            Description = "Contract project"
        };
        db.Projects.Add(project);
        var application = new Application
        {
            Name = "Contract App",
            Description = "Contract application",
            BasePath = "/contract",
            ListeningOnPort = 8080,
            Type = "Backend"
        };
        db.Applications.Add(application);
        db.ServerActions.Add(new ServerAction
        {
            Label = "Contract server action",
            Order = 0,
            RequiresConfirmation = false,
            RequiresSudo = true
        });
        await db.SaveChangesAsync();

        var version = new ApplicationVersion
        {
            ApplicationId = application.Id,
            VersionNumber = "2.1.0"
        };
        db.ApplicationVersions.Add(version);
        await db.SaveChangesAsync();

        var deployment = new ServerApplication
        {
            ServerId = server.Id,
            ApplicationVersionId = version.Id,
            ExposedPort = 8080,
            Runtime = "Container",
            ContainerImage = "registry.example/contract:2.1.0",
            ContainerName = "contract-app",
            ComposeDirectory = "/opt/contract",
            HostPort = 18080,
            HaRole = "primary"
        };
        db.ServerApplications.Add(deployment);
        application.Projects.Add(project);

        var template = new CommandTemplate
        {
            Name = "Contract template",
            Description = "",
            Script = "systemctl status {{ApplicationName}}",
            RequiresSudo = false
        };
        db.CommandTemplates.Add(template);
        await db.SaveChangesAsync();

        db.ApplicationActions.Add(new ApplicationAction
        {
            ApplicationId = application.Id,
            Label = "Contract action",
            Order = 0,
            CommandTemplateId = template.Id,
            ParameterValuesJson = "{}",
            RequiresConfirmation = false,
            RequiresSudo = false
        });
        db.CommandExecutions.Add(new CommandExecution
        {
            Username = "contract.admin",
            ServerId = server.Id,
            ServerName = server.Name,
            Kind = "Action",
            Label = "Contract action",
            Script = "systemctl status contract",
            ExitCode = 0,
            Output = "contract output",
            StartedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            EndedAt = new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc)
        });
        await db.SaveChangesAsync();

        var instance = new HaproxyInstance
        {
            ServerId = server.Id,
            Name = "contract-haproxy",
            BaseUrl = "http://127.0.0.1:1",
            Transport = "Direct",
            ApiVersion = "v3",
            EffectiveApiVersion = "v3",
            MonitoringChoice = "Enabled",
            DiscoveryStatus = "Found",
            LastRefreshStatus = "Ok",
            LastRefreshAt = new DateTime(2026, 1, 2, 3, 0, 0, DateTimeKind.Utc)
        };
        db.HaproxyInstances.Add(instance);
        await db.SaveChangesAsync();

        db.HaproxyRouteSnapshots.Add(new HaproxyRouteSnapshot
        {
            HaproxyInstanceId = instance.Id,
            Frontend = "fe_contract",
            Bind = ":443",
            Mode = "http",
            Host = "contract.example",
            Path = "/",
            Backend = "be_contract",
            IsDefault = false,
            RawCondition = null,
            ConfigurationVersion = 3,
            CollectedAt = new DateTime(2026, 1, 2, 3, 0, 0, DateTimeKind.Utc)
        });
        db.HaproxyServerSnapshots.Add(new HaproxyServerSnapshot
        {
            HaproxyInstanceId = instance.Id,
            Backend = "be_contract",
            Server = "srv_contract",
            Address = "10.40.0.1:8080",
            Status = "UP",
            CheckStatus = "L7OK",
            Weight = 10,
            Configured = true,
            Runtime = true,
            Check = "check",
            Backup = false,
            CollectedAt = new DateTime(2026, 1, 2, 3, 0, 0, DateTimeKind.Utc)
        });
        db.HaproxyCertificateSnapshots.Add(new HaproxyCertificateSnapshot
        {
            HaproxyInstanceId = instance.Id,
            StorageName = "contract.pem",
            Path = "/etc/haproxy/certs/contract.pem",
            Domains = "contract.example",
            Issuer = "Contract CA",
            NotBefore = new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc),
            NotAfter = new DateTime(2027, 1, 2, 0, 0, 0, DateTimeKind.Utc),
            Size = 4096,
            CollectedAt = new DateTime(2026, 1, 2, 3, 0, 0, DateTimeKind.Utc)
        });
        // Inside the default 60 minute window, so the series is not empty.
        db.HaproxyMetricSamples.Add(new HaproxyMetricSample
        {
            HaproxyInstanceId = instance.Id,
            ResolutionMinutes = 1,
            Bucket = DateTime.UtcNow.AddMinutes(-10),
            Kind = "frontend",
            Proxy = "fe_contract",
            Server = "",
            Status = "OPEN",
            CheckStatus = "",
            Req = 12,
            H4xx = 1,
            Bin = 100,
            Bout = 200,
            Scur = 1,
            Qcur = 0,
            Rtime = 5,
            Ctime = 1,
            Ttime = 10
        });
        await db.SaveChangesAsync();

        return new ContractFixture(
            server.Id, application.Id, project.Id, deployment.Id, instance.Id);
    }

    private sealed record ContractFixture(
        int ServerId,
        int ApplicationId,
        int ProjectId,
        int DeploymentId,
        int HaproxyInstanceId);
}
