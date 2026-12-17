using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using InfraOrgIt.Api.BuildingBlocks.Auth;
using InfraOrgIt.Api.BuildingBlocks.Security;
using InfraOrgIt.Api.Features.Haproxy;
using InfraOrgIt.Api.Features.Inventory;
using InfraOrgIt.Api.Infrastructure.Files;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using InfraOrgIt.Api.Infrastructure.Ssh;
using InfraOrgIt.IntegrationTests.Legacy;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InfraOrgIt.IntegrationTests;

public sealed class InventoryApiTests : IAsyncLifetime
{

    private static readonly string TestCredentialKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;
    private readonly FakeSsh _ssh = new();
    private readonly FakeFileTransfer _files = new();
    private readonly RecordingHttpHandler _outbound = new();

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("InventoryApiTests");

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
            builder.UseSetting("ServerAccess:CredentialKeys:1", TestCredentialKey);
            builder.UseSetting("ServerAccess:CommandTimeoutMinutes", "1");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISshConnector>();
                services.AddSingleton<ISshConnector>(_ssh);
                services.RemoveAll<IFileTransferConnector>();
                services.AddSingleton<IFileTransferConnector>(_files);
                services.RemoveAll<IEndOfLifeCatalog>();
                services.AddSingleton<IEndOfLifeCatalog>(new FakeCatalog());
                services.AddHttpClient("application-api")
                    .ConfigurePrimaryHttpMessageHandler(() => _outbound);
            });
        });

    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Application_environments_come_from_its_deployments()
    {
        var deployed = await SeedEnvironmentAsync("dep-env");
        var idle = await SeedEnvironmentAsync("idle-env");
        var catalog = await SeedCatalogAsync(deployed.ServerId, "dep-app");

        using var admin = await ClientForAsync("env.deployment", systemAdmin: true);

        var listed = await admin.GetFromJsonAsync<JsonElement>(
            $"/api/applications/{catalog.ApplicationId}/environments");
        var ids = listed.EnumerateArray()
            .Select(x => x.GetProperty("environmentId").GetInt32())
            .ToList();
        Assert.Equal([deployed.EnvironmentId], ids);

        var rejected = await SendAsync(
            admin, HttpMethod.Put,
            $"/api/applications/{catalog.ApplicationId}/environments/{idle.EnvironmentId}",
            new { hostname = "http://idle.local", ignoreSslErrors = false });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);

        var accepted = await SendAsync(
            admin, HttpMethod.Put,
            $"/api/applications/{catalog.ApplicationId}/environments/{deployed.EnvironmentId}",
            new { hostname = "http://deployed.local", ignoreSslErrors = false });
        Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
    }

    [Fact]
    public async Task Callback_without_login_cookie_retries_login_once()
    {
        using var client = _factory.CreateClient(
            new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var first = await client.GetAsync("/auth/callback?code=abc&state=def");
        Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        Assert.Equal("/auth/login", first.Headers.Location?.OriginalString);

        var cookie = first.Headers.GetValues("Set-Cookie")
            .First(value => value.StartsWith("infraorgit_relogin="))
            .Split(';')[0];
        client.DefaultRequestHeaders.Add("Cookie", cookie);

        var second = await client.GetAsync("/auth/callback?code=abc&state=def");
        Assert.Equal(HttpStatusCode.Redirect, second.StatusCode);
        Assert.Contains("/login-error", second.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Menus_are_translated_by_language()
    {
        using var admin = await ClientForAsync("menu.i18n", systemAdmin: true);

        var english = await admin.GetFromJsonAsync<JsonElement>("/api/menus?lang=en");
        var englishNames = english.EnumerateArray()
            .Select(x => x.GetProperty("name").GetString())
            .ToList();
        Assert.Contains("Environments", englishNames);
        Assert.Contains("Applications", englishNames);

        var italian = await admin.GetFromJsonAsync<JsonElement>("/api/menus?lang=it");
        var italianNames = italian.EnumerateArray()
            .Select(x => x.GetProperty("name").GetString())
            .ToList();
        Assert.Contains("Ambienti", italianNames);
    }

    [Fact]
    public async Task Credentials_download_to_an_enrolled_device_only()
    {
        using var admin = await ClientForAsync("cred.admin", systemAdmin: true);
        using var owner = await ClientForAsync("cred.owner");
        using var other = await ClientForAsync("cred.other");

        int ownerId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            ownerId = await db.Users.Where(x => x.Username == "cred.owner")
                .Select(x => x.Id).SingleAsync();
        }

        using var rsa = RSA.Create(3072);
        var publicKey = rsa.ExportSubjectPublicKeyInfoPem();
        var fingerprint = Convert.ToBase64String(
                SHA256.HashData(rsa.ExportSubjectPublicKeyInfo()))
            .TrimEnd('=');
        var registered = await ReadAsync(await SendAsync(
            owner, HttpMethod.Post, "/api/devices",
            new { name = "test-desktop", publicKeyPem = publicKey, fingerprint }));
        var deviceId = registered.GetProperty("id").GetInt32();
        Assert.Equal(fingerprint, registered.GetProperty("fingerprint").GetString());

        var created = await ReadAsync(await SendAsync(
            admin, HttpMethod.Post, "/api/server-credentials", new
            {
                name = "cred-" + Guid.NewGuid().ToString("N")[..8],
                username = "deploy",
                authType = "Password",
                secret = "s3cret-value",
                ownerUserId = ownerId,
                allowOffline = true
            }));
        var credentialId = created.GetProperty("id").GetInt32();
        Assert.Equal("cred.owner", created.GetProperty("ownerUsername").GetString());
        Assert.True(created.GetProperty("allowOffline").GetBoolean());
        Assert.Equal(ownerId, created.GetProperty("ownerUserId").GetInt32());

        var ownerList = await ReadAsync(
            await owner.GetAsync("/api/server-credentials/downloadable"));
        Assert.Contains(
            ownerList.EnumerateArray(),
            item => item.GetProperty("id").GetInt32() == credentialId);
        var otherList = await ReadAsync(
            await other.GetAsync("/api/server-credentials/downloadable"));
        Assert.DoesNotContain(
            otherList.EnumerateArray(),
            item => item.GetProperty("id").GetInt32() == credentialId);

        var denied = await SendAsync(
            other, HttpMethod.Post,
            $"/api/server-credentials/{credentialId}/download",
            new { deviceId });
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

        var download = await ReadAsync(await SendAsync(
            owner, HttpMethod.Post,
            $"/api/server-credentials/{credentialId}/download",
            new { deviceId }));
        var payload = download.GetProperty("payload");
        var key = rsa.Decrypt(
            Convert.FromBase64String(payload.GetProperty("wrappedKey").GetString()!),
            RSAEncryptionPadding.OaepSHA256);
        var nonce = Convert.FromBase64String(payload.GetProperty("nonce").GetString()!);
        var ciphertext = Convert.FromBase64String(
            payload.GetProperty("ciphertext").GetString()!);
        var tag = Convert.FromBase64String(payload.GetProperty("tag").GetString()!);
        var aad = Encoding.UTF8.GetBytes(payload.GetProperty("aad").GetString()!);
        var plaintext = new byte[ciphertext.Length];
        using (var aes = new AesGcm(key, tag.Length))
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        using var secret = JsonDocument.Parse(plaintext);
        Assert.Equal("s3cret-value", secret.RootElement.GetProperty("secret").GetString());

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            Assert.True(await db.AuditEvents.AnyAsync(
                x => x.Kind == "CredentialDownload" &&
                     x.TargetId == credentialId));
        }

        var seeded = await SeedEnvironmentAsync("cred-assign");
        var assignment = await SendAsync(
            admin, HttpMethod.Put, $"/api/servers/{seeded.ServerId}/ssh",
            new { credentialId, sshPort = 22 });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, assignment.StatusCode);

        var sharedEnv = await SeedEnvironmentAsync("cred-shared");
        await AssignEnvironmentRoleAsync(
            admin, sharedEnv.ProviderEnvironmentId, "cred.owner",
            "ServerOperator", owner);
        var sharedName = "shared-" + Guid.NewGuid().ToString("N")[..8];
        var shared = await ReadAsync(await SendAsync(
            admin, HttpMethod.Post, "/api/server-credentials", new
            {
                name = sharedName,
                username = "deploy",
                authType = "Password",
                secret = "shared-secret",
                ownerUserId = (int?)null,
                allowOffline = false
            }));
        var sharedId = shared.GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(
            admin, HttpMethod.Put, $"/api/servers/{sharedEnv.ServerId}/ssh",
            new { credentialId = sharedId, sshPort = 22 })).StatusCode);

        var sharedList = await ReadAsync(
            await owner.GetAsync("/api/server-credentials/downloadable"));
        Assert.Contains(
            sharedList.EnumerateArray(),
            item => item.GetProperty("id").GetInt32() == sharedId);
        var sharedDownload = await SendAsync(
            owner, HttpMethod.Post,
            $"/api/server-credentials/{sharedId}/download",
            new { deviceId });
        Assert.True(
            sharedDownload.IsSuccessStatusCode,
            await sharedDownload.Content.ReadAsStringAsync());
        var sharedDenied = await SendAsync(
            other, HttpMethod.Post,
            $"/api/server-credentials/{sharedId}/download",
            new { deviceId });
        Assert.Equal(HttpStatusCode.NotFound, sharedDenied.StatusCode);

        var convert = await SendAsync(
            admin, HttpMethod.Put, $"/api/server-credentials/{sharedId}", new
            {
                name = sharedName,
                username = "deploy",
                authType = "Password",
                secret = (string?)null,
                ownerUserId = ownerId,
                allowOffline = false
            });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, convert.StatusCode);

        var revoked = await SendAsync(
            owner, HttpMethod.Delete, $"/api/devices/{deviceId}");
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        var afterRevoke = await SendAsync(
            owner, HttpMethod.Post,
            $"/api/server-credentials/{credentialId}/download",
            new { deviceId });
        Assert.Equal(HttpStatusCode.Forbidden, afterRevoke.StatusCode);

    }

    [Fact]
    public async Task Client_events_are_idempotent_and_audited()
    {
        using var admin = await ClientForAsync("client.events", systemAdmin: true);
        var eventId = Guid.NewGuid().ToString("N");
        var body = new
        {
            events = new object[]
            {
                new
                {
                    eventId,
                    kind = "check.tcp",
                    occurredAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                    outcome = "Ok",
                    targetHost = "127.0.0.1",
                    targetPort = 443,
                    durationMs = 12,
                    detail = "TCP OK"
                },
                new
                {
                    eventId = Guid.NewGuid().ToString("N"),
                    kind = "check.http",
                    occurredAt = DateTimeOffset.UtcNow,
                    outcome = "Error",
                    targetHost = "example.com",
                    targetPort = 443,
                    durationMs = 500,
                    errorCode = "ECONNREFUSED",
                    detail = "Connection refused"
                }
            }
        };

        var first = await ReadAsync(await SendAsync(
            admin, HttpMethod.Post, "/api/client-events", body));
        Assert.Equal(2, first.GetProperty("accepted").GetArrayLength());
        Assert.Equal(0, first.GetProperty("duplicates").GetArrayLength());

        var second = await ReadAsync(await SendAsync(
            admin, HttpMethod.Post, "/api/client-events", body));
        Assert.Equal(0, second.GetProperty("accepted").GetArrayLength());
        Assert.Equal(2, second.GetProperty("duplicates").GetArrayLength());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.Equal(2, await db.ClientEvents.CountAsync(
            x => x.Username == "client.events"));
        var audit = await db.AuditEvents.AsNoTracking()
            .SingleAsync(x => x.CorrelationId == eventId);
        Assert.Equal("ClientCheck", audit.Kind);
        Assert.Equal("check.tcp", audit.Action);
        Assert.Contains("Desktop", audit.DetailJson);
    }

    [Fact]
    public async Task Applications_round_trip_translations()
    {
        using var admin = await ClientForAsync("app.i18n", systemAdmin: true);
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var created = await SendAsync(admin, HttpMethod.Post, "/api/applications", new
        {
            name = "Catalog " + suffix,
            description = "Base description",
            basePath = "/catalog-" + suffix,
            listeningOnPort = 8081,
            type = "Backend",
            translations = new
            {
                it = new { name = "Catalogo " + suffix, description = "Descrizione" },
                fr = new { name = "Catalogue " + suffix, description = "" }
            }
        });
        var application = await ReadAsync(created);
        var id = application.GetProperty("id").GetInt32();
        var translations = application.GetProperty("translations");
        Assert.Equal("Catalogo " + suffix,
            translations.GetProperty("it").GetProperty("name").GetString());
        Assert.Equal("Descrizione",
            translations.GetProperty("it").GetProperty("description").GetString());

        var detail = await ReadAsync(await admin.GetAsync($"/api/applications/{id}"));
        Assert.Equal("Catalogue " + suffix,
            detail.GetProperty("translations").GetProperty("fr").GetProperty("name").GetString());

        // Updating one language leaves the others alone; an empty value clears it.
        var update = await SendAsync(admin, HttpMethod.Put, $"/api/applications/{id}", new
        {
            name = "Catalog " + suffix,
            description = "Base description",
            basePath = "/catalog-" + suffix,
            listeningOnPort = 8081,
            type = "Backend",
            translations = new { it = new { name = "", description = "" } }
        });
        Assert.Equal(HttpStatusCode.NoContent, update.StatusCode);

        var cleared = await ReadAsync(await admin.GetAsync($"/api/applications/{id}"));
        var clearedTranslations = cleared.GetProperty("translations");
        Assert.False(clearedTranslations.TryGetProperty("it", out _));
        Assert.Equal("Catalogue " + suffix,
            clearedTranslations.GetProperty("fr").GetProperty("name").GetString());
    }

    [Fact]
    public async Task Api_call_history_never_stores_query_api_keys()
    {
        using var admin = await ClientForAsync("call.secret", systemAdmin: true);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync("call-" + suffix);
        var catalog = await SeedCatalogAsync(seeded.ServerId, suffix);
        const string secret = "s3cr3t-value";

        var environment = await SendAsync(admin, HttpMethod.Put,
            $"/api/applications/{catalog.ApplicationId}/environments/{seeded.EnvironmentId}",
            new { hostname = "http://call-" + suffix + ".local", ignoreSslErrors = false });
        Assert.Equal(HttpStatusCode.NoContent, environment.StatusCode);

        var api = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
            $"/api/application-versions/{catalog.VersionId}/apis",
            new { url = "/health?existing=1", requestType = "GET", description = "Health" }));
        var apiId = api.GetProperty("id").GetInt32();

        var key = await SendAsync(admin, HttpMethod.Post,
            $"/api/applications/{catalog.ApplicationId}/api-keys",
            new
            {
                name = "token",
                location = "Query",
                value = secret,
                environmentId = seeded.EnvironmentId
            });
        Assert.Equal(HttpStatusCode.OK, key.StatusCode);

        var success = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
            $"/api/application-version-apis/{apiId}/call",
            new
            {
                environmentId = seeded.EnvironmentId,
                query = new { verbose = "1", token = secret },
                save = true
            }));
        var callId = success.GetProperty("callId").GetInt32();

        // The outbound request keeps the real secret; the history does not.
        Assert.Contains($"token={secret}", _outbound.LastUri!.Query);
        var stored = await ReadAsync(await admin.GetAsync($"/api/api-calls/{callId}"));
        var storedUrl = stored.GetProperty("url").GetString()!;
        Assert.Contains("existing=1", storedUrl);
        Assert.Contains("verbose=1", storedUrl);
        Assert.Contains("token=***", storedUrl);
        Assert.DoesNotContain(secret, storedUrl);
        var storedQuery = stored.GetProperty("queryJson").GetString();
        Assert.DoesNotContain(secret, storedQuery);
        Assert.Contains("***", storedQuery);

        // The failure path persists the redacted URL too.
        _outbound.Fail = true;
        var failure = await SendAsync(admin, HttpMethod.Post,
            $"/api/application-version-apis/{apiId}/call",
            new { environmentId = seeded.EnvironmentId, save = true });
        Assert.Equal(HttpStatusCode.BadGateway, failure.StatusCode);

        var list = await ReadAsync(await admin.GetAsync(
            $"/api/api-calls?applicationId={catalog.ApplicationId}"));
        var items = list.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.All(items.EnumerateArray(), item =>
            Assert.DoesNotContain(secret, item.GetProperty("url").GetString()));

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var rows = await db.ApplicationApiCalls.AsNoTracking()
                .Where(x => x.ApplicationVersionApiId == apiId)
                .Select(x => new { x.Url, x.QueryJson })
                .ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.All(rows, row =>
            {
                Assert.DoesNotContain(secret, row.Url);
                Assert.DoesNotContain(secret, row.QueryJson ?? "");
            });
        }
    }

    [Fact]
    public async Task Api_call_history_is_scoped_to_the_user()
    {
        int ownerCallId;
        int otherCallId;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var environment = new EnvironmentDefinition { Name = "TESTHIST", Description = "storico" };
            db.EnvironmentDefinitions.Add(environment);
            await db.SaveChangesAsync();
            var environmentId = environment.Id;

            var ownerCall = new ApplicationApiCall
            {
                Username = "history.owner",
                EnvironmentDefinitionId = environmentId,
                Method = "GET",
                Url = "http://example.test/owner",
                DurationMs = 1,
                ResponseSizeBytes = 2,
                ResponseBody = "{}"
            };
            var otherCall = new ApplicationApiCall
            {
                Username = "history.other",
                EnvironmentDefinitionId = environmentId,
                Method = "GET",
                Url = "http://example.test/other",
                DurationMs = 1,
                ResponseSizeBytes = 2,
                ResponseBody = "{}"
            };
            db.ApplicationApiCalls.AddRange(ownerCall, otherCall);
            await db.SaveChangesAsync();
            ownerCallId = ownerCall.Id;
            otherCallId = otherCall.Id;
        }

        using var owner = await ClientForAsync("history.owner");
        var ownerList = await owner.GetFromJsonAsync<JsonElement>("/api/api-calls");
        Assert.Equal(1, ownerList.GetProperty("total").GetInt32());
        Assert.Equal(ownerCallId, ownerList.GetProperty("items")[0].GetProperty("id").GetInt32());

        var denied = await owner.GetAsync($"/api/api-calls/{otherCallId}");
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

        using var other = await ClientForAsync("history.other");
        var otherList = await other.GetFromJsonAsync<JsonElement>("/api/api-calls");
        Assert.Equal(1, otherList.GetProperty("total").GetInt32());
        Assert.Equal(otherCallId, otherList.GetProperty("items")[0].GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task Provider_writes_require_system_admin()
    {
        using var viewer = await ClientForAsync("provider.viewer");
        using var admin = await ClientForAsync("provider.admin", systemAdmin: true);

        var denied = await SendAsync(viewer, HttpMethod.Post, "/api/providers", new { name = "Negato" });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var readable = await viewer.GetAsync("/api/providers");
        Assert.Equal(HttpStatusCode.OK, readable.StatusCode);

        var created = await SendAsync(admin, HttpMethod.Post, "/api/providers", new { name = "Cloud" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var id = (await ReadAsync(created)).GetProperty("id").GetInt32();

        var page = await ReadAsync(await admin.GetAsync("/api/providers?q=Cloud"));
        Assert.Equal(1, page.GetProperty("total").GetInt32());

        var updated = await SendAsync(admin, HttpMethod.Put, $"/api/providers/{id}", new { name = "Cloud 2" });
        Assert.Equal(HttpStatusCode.NoContent, updated.StatusCode);

        var deleted = await SendAsync(admin, HttpMethod.Delete, $"/api/providers/{id}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        var missing = await admin.GetAsync($"/api/providers/{id}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Catalog_supports_application_version_api_and_query_param()
    {
        using var admin = await ClientForAsync("catalog.admin", systemAdmin: true);

        var application = await SendAsync(admin, HttpMethod.Post, "/api/applications", new
        {
            name = "Portale",
            description = "Portale web",
            basePath = "/portale",
            listeningOnPort = 8080
        });
        Assert.Equal(HttpStatusCode.OK, application.StatusCode);
        var applicationId = (await ReadAsync(application)).GetProperty("id").GetInt32();

        var version = await SendAsync(admin, HttpMethod.Post, $"/api/applications/{applicationId}/versions",
            new { versionNumber = "1.0.0" });
        Assert.Equal(HttpStatusCode.OK, version.StatusCode);
        var versionId = (await ReadAsync(version)).GetProperty("id").GetInt32();

        var api = await SendAsync(admin, HttpMethod.Post, $"/api/application-versions/{versionId}/apis", new
        {
            url = "/health",
            requestType = "GET",
            description = "Health check"
        });
        Assert.Equal(HttpStatusCode.OK, api.StatusCode);
        var apiId = (await ReadAsync(api)).GetProperty("id").GetInt32();

        var param = await SendAsync(admin, HttpMethod.Post, $"/api/application-version-apis/{apiId}/query-params",
            new { name = "verbose", paramType = "Bool" });
        Assert.Equal(HttpStatusCode.OK, param.StatusCode);
        var paramId = (await ReadAsync(param)).GetProperty("id").GetInt32();

        var apis = (await ReadAsync(await admin.GetAsync($"/api/application-versions/{versionId}/apis")))
            .GetProperty("items");
        Assert.Equal(1, apis.GetArrayLength());
        Assert.Equal(1, apis[0].GetProperty("queryParamCount").GetInt32());

        var updatedVersion = await SendAsync(admin, HttpMethod.Put,
            $"/api/application-versions/{versionId}",
            new { applicationId, versionNumber = "1.0.1" });
        Assert.Equal(HttpStatusCode.NoContent, updatedVersion.StatusCode);
        var versions = (await ReadAsync(await admin.GetAsync($"/api/applications/{applicationId}/versions")))
            .GetProperty("items");
        Assert.Equal("1.0.1", versions[0].GetProperty("versionNumber").GetString());

        var updatedApi = await SendAsync(admin, HttpMethod.Put,
            $"/api/application-version-apis/{apiId}",
            new
            {
                applicationVersionId = versionId,
                url = "/healthz",
                requestType = "GET",
                description = "Health check aggiornato"
            });
        Assert.Equal(HttpStatusCode.NoContent, updatedApi.StatusCode);

        var updatedParam = await SendAsync(admin, HttpMethod.Put,
            $"/api/application-api-query-params/{paramId}",
            new { applicationApiId = apiId, name = "v", paramType = "String" });
        Assert.Equal(HttpStatusCode.NoContent, updatedParam.StatusCode);

        var invalidParam = await SendAsync(admin, HttpMethod.Post,
            $"/api/application-version-apis/{apiId}/query-params",
            new { name = "x", paramType = "Unknown" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidParam.StatusCode);

        var deleteVersion = await SendAsync(admin, HttpMethod.Delete, $"/api/application-versions/{versionId}");
        Assert.Equal(HttpStatusCode.NoContent, deleteVersion.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            Assert.False(await db.ApplicationVersions.AnyAsync(x => x.Id == versionId));
            Assert.False(await db.ApplicationVersionApis.AnyAsync(x => x.Id == apiId));
            Assert.False(await db.ApplicationApiQueryParams.AnyAsync(x => x.Id == paramId));
        }

        var deleteApplication = await SendAsync(admin, HttpMethod.Delete, $"/api/applications/{applicationId}");
        Assert.Equal(HttpStatusCode.NoContent, deleteApplication.StatusCode);
    }

    [Fact]
    public async Task Server_writes_require_environment_admin_and_block_delete_with_deployments()
    {
        using var systemAdmin = await ClientForAsync("server.system", systemAdmin: true);
        using var envAdmin = await ClientForAsync("server.envadmin");
        using var operatorUser = await ClientForAsync("server.operator");
        using var outsider = await ClientForAsync("server.outsider");

        var environmentId = await CreateProviderEnvironmentAsync(systemAdmin);
        var versionId = await CreateApplicationVersionAsync(systemAdmin);

        var systemAdminAttempt = await SendAsync(systemAdmin, HttpMethod.Post, "/api/servers", new
        {
            providerEnvironmentId = environmentId,
            name = "srv-1",
            ipAddress = "10.0.0.10",
            hostname = "srv-1.local"
        });
        Assert.Equal(HttpStatusCode.Forbidden, systemAdminAttempt.StatusCode);

        await AssignEnvironmentRoleAsync(
            systemAdmin, environmentId, "server.envadmin", "ServerAdmin", envAdmin);
        await AssignEnvironmentRoleAsync(
            systemAdmin, environmentId, "server.operator", "ServerOperator", operatorUser);

        var operatorAttempt = await SendAsync(operatorUser, HttpMethod.Post, "/api/servers", new
        {
            providerEnvironmentId = environmentId,
            name = "srv-op",
            ipAddress = "10.0.0.11",
            hostname = "srv-op.local"
        });
        Assert.Equal(HttpStatusCode.Forbidden, operatorAttempt.StatusCode);

        var created = await SendAsync(envAdmin, HttpMethod.Post, "/api/servers", new
        {
            providerEnvironmentId = environmentId,
            name = "srv-1",
            ipAddress = "10.0.0.10",
            hostname = "srv-1.local",
            sshPort = 2222
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var createdBody = await ReadAsync(created);
        var serverId = createdBody.GetProperty("id").GetInt32();
        Assert.Equal(2222, createdBody.GetProperty("sshPort").GetInt32());

        var deploy = await SendAsync(envAdmin, HttpMethod.Post, $"/api/servers/{serverId}/applications",
            new { applicationVersionId = versionId, exposedPort = 8080 });
        Assert.Equal(HttpStatusCode.OK, deploy.StatusCode);
        var deployId = (await ReadAsync(deploy)).GetProperty("id").GetInt32();

        var blockedDelete = await SendAsync(envAdmin, HttpMethod.Delete, $"/api/servers/{serverId}");
        Assert.Equal(HttpStatusCode.Conflict, blockedDelete.StatusCode);

        var invalidRoute = await SendAsync(envAdmin, HttpMethod.Put,
            $"/api/server-applications/{deployId}",
            new { serverId, applicationVersionId = versionId, exposedPort = 8080, proxyRouteId = 10 });
        Assert.Equal(HttpStatusCode.NotFound, invalidRoute.StatusCode);

        var invalidFilter = await envAdmin.GetAsync("/api/servers?environmentId=abc");
        Assert.Equal(HttpStatusCode.BadRequest, invalidFilter.StatusCode);

        var outsiderAttempt = await SendAsync(outsider, HttpMethod.Put, $"/api/servers/{serverId}", new
        {
            providerEnvironmentId = environmentId,
            name = "srv-1",
            ipAddress = "10.0.0.10",
            hostname = "srv-1.local"
        });
        Assert.Equal(HttpStatusCode.Forbidden, outsiderAttempt.StatusCode);

        var access = await ReadAsync(await envAdmin.GetAsync("/api/server-access/me"));
        var adminEnvironmentIds = access.GetProperty("adminEnvironmentIds")
            .EnumerateArray().Select(x => x.GetInt32()).ToArray();
        Assert.Contains(environmentId, adminEnvironmentIds);
    }

    [Fact]
    public async Task Provider_environment_pair_change_is_blocked_when_in_use()
    {
        using var admin = await ClientForAsync("pair.admin", systemAdmin: true);
        var providerEnvironmentId = await CreateProviderEnvironmentAsync(admin);
        var providerEnvironment = await ReadAsync(
            await admin.GetAsync($"/api/provider-environments/{providerEnvironmentId}"));
        var providerId = providerEnvironment.GetProperty("providerId").GetInt32();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var otherEnvironment = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/environments",
            new { name = "Alt " + suffix, description = "" }));
        var otherEnvironmentId = otherEnvironment.GetProperty("id").GetInt32();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            db.Servers.Add(new Server
            {
                ProviderEnvironmentId = providerEnvironmentId,
                Name = "Guard " + suffix,
                IpAddress = "10.0.0.50",
                Hostname = "guard.local"
            });
            await db.SaveChangesAsync();
        }

        var response = await SendAsync(admin, HttpMethod.Put,
            $"/api/provider-environments/{providerEnvironmentId}",
            new { providerId, environmentId = otherEnvironmentId });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Provider_environment_and_project_links_are_guarded()
    {
        using var admin = await ClientForAsync("links.admin", systemAdmin: true);

        var provider = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/providers",
            new { name = "Provider link" }));
        var providerId = provider.GetProperty("id").GetInt32();

        var environment = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/environments",
            new { name = "Produzione link", description = "Ambiente" }));
        var environmentId = environment.GetProperty("id").GetInt32();

        var providerEnvironment = await SendAsync(admin, HttpMethod.Post, "/api/provider-environments",
            new { providerId, environmentId });
        Assert.Equal(HttpStatusCode.OK, providerEnvironment.StatusCode);
        var providerEnvironmentId = (await ReadAsync(providerEnvironment)).GetProperty("id").GetInt32();

        var blockedProviderDelete = await SendAsync(admin, HttpMethod.Delete, $"/api/providers/{providerId}");
        Assert.Equal(HttpStatusCode.Conflict, blockedProviderDelete.StatusCode);

        var application = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/applications", new
        {
            name = "App link",
            description = "",
            basePath = "/link",
            listeningOnPort = 9000
        }));
        var applicationId = application.GetProperty("id").GetInt32();

        var project = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/projects",
            new { name = "Progetto link", description = "Demo" }));
        var projectId = project.GetProperty("id").GetInt32();

        var link = await SendAsync(admin, HttpMethod.Post, $"/api/projects/{projectId}/applications",
            new { applicationId });
        Assert.Equal(HttpStatusCode.NoContent, link.StatusCode);

        var fromProject = await ReadAsync(await admin.GetAsync($"/api/projects/{projectId}/applications"));
        Assert.Equal(1, fromProject.GetArrayLength());

        var fromApplication = await ReadAsync(await admin.GetAsync($"/api/applications/{applicationId}/projects"));
        Assert.Equal(1, fromApplication.GetArrayLength());

        var unlink = await SendAsync(admin, HttpMethod.Delete,
            $"/api/projects/{projectId}/applications/{applicationId}");
        Assert.Equal(HttpStatusCode.NoContent, unlink.StatusCode);

        var deleteEnvironment = await SendAsync(admin, HttpMethod.Delete,
            $"/api/provider-environments/{providerEnvironmentId}");
        Assert.Equal(HttpStatusCode.NoContent, deleteEnvironment.StatusCode);
    }

    [Fact]
    public async Task Environment_delete_is_guarded_and_works_when_unused()
    {
        using var admin = await ClientForAsync("env.delete", systemAdmin: true);
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var environment = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
            "/api/environments", new { name = "Delete env " + suffix, description = "" }));
        var environmentId = environment.GetProperty("id").GetInt32();

        var provider = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
            "/api/providers", new { name = "Delete provider " + suffix }));
        var providerId = provider.GetProperty("id").GetInt32();

        var pair = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
            "/api/provider-environments", new { providerId, environmentId }));
        var pairId = pair.GetProperty("id").GetInt32();

        var blocked = await SendAsync(admin, HttpMethod.Delete,
            $"/api/environments/{environmentId}");
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(admin, HttpMethod.Delete,
            $"/api/provider-environments/{pairId}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(admin, HttpMethod.Delete,
            $"/api/environments/{environmentId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await admin.GetAsync($"/api/environments/{environmentId}")).StatusCode);
    }

    [Fact]
    public async Task Credential_secret_is_encrypted_and_never_returned()
    {
        using var admin = await ClientForAsync("cred.admin", systemAdmin: true);
        using var viewer = await ClientForAsync("cred.viewer");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);

        var created = await SendAsync(admin, HttpMethod.Post, "/api/server-credentials", new
        {
            name = "Credenziale " + suffix,
            username = "root",
            authType = "Password",
            secret = "super-secret"
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var raw = await created.Content.ReadAsStringAsync();
        Assert.DoesNotContain("super-secret", raw);
        var credentialId = JsonDocument.Parse(raw).RootElement.GetProperty("id").GetInt32();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var row = await db.ServerCredentials.SingleAsync(x => x.Id == credentialId);
            Assert.NotEqual("super-secret", row.EncryptedSecret);
            var cipher = scope.ServiceProvider.GetRequiredService<CredentialCipher>();
            Assert.Equal("super-secret", cipher.Decrypt(row.EncryptedSecret, row.KeyVersion));
        }

        var denied = await viewer.GetAsync("/api/server-credentials");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var assign = await SendAsync(admin, HttpMethod.Put, $"/api/servers/{seeded.ServerId}/ssh",
            new { credentialId, sshPort = 2222 });
        Assert.Equal(HttpStatusCode.NoContent, assign.StatusCode);

        var server = await ReadAsync(await admin.GetAsync($"/api/servers/{seeded.ServerId}"));
        Assert.Equal("Credenziale " + suffix, server.GetProperty("credentialName").GetString());

        var byCredential = await ReadAsync(await admin.GetAsync(
            $"/api/servers?q=Credenziale%20{suffix}&pageSize=200"));
        Assert.Contains(byCredential.GetProperty("items").EnumerateArray(),
            x => x.GetProperty("id").GetInt32() == seeded.ServerId);

        var byEnvironment = await ReadAsync(await admin.GetAsync(
            $"/api/servers?q=Topo%20Env%20{suffix}&pageSize=200"));
        Assert.Contains(byEnvironment.GetProperty("items").EnumerateArray(),
            x => x.GetProperty("id").GetInt32() == seeded.ServerId);

        var blocked = await SendAsync(admin, HttpMethod.Delete,
            $"/api/server-credentials/{credentialId}");
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);

        var unassign = await SendAsync(admin, HttpMethod.Put, $"/api/servers/{seeded.ServerId}/ssh",
            new { credentialId = (int?)null, sshPort = 2222 });
        Assert.Equal(HttpStatusCode.NoContent, unassign.StatusCode);

        var deleted = await SendAsync(admin, HttpMethod.Delete,
            $"/api/server-credentials/{credentialId}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
    }

    [Fact]
    public async Task Action_run_is_audited_redacted_and_idempotent()
    {
        using var admin = await ClientForAsync("action.admin", systemAdmin: true);
        using var operatorUser = await ClientForAsync("action.operator");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        var catalog = await SeedCatalogAsync(seeded.ServerId, suffix);
        await AssignEnvironmentRoleAsync(admin, seeded.ProviderEnvironmentId,
            "action.operator", "ServerOperator", operatorUser);

        var credential = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
            "/api/server-credentials", new
            {
                name = "Credenziale azione " + suffix,
                username = "root",
                authType = "Password",
                secret = "secret"
            }));
        await SendAsync(admin, HttpMethod.Put, $"/api/servers/{seeded.ServerId}/ssh", new
        {
            credentialId = credential.GetProperty("id").GetInt32(),
            sshPort = 22
        });

        var template = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/command-templates",
            new
            {
                name = "Template " + suffix,
                description = "",
                script = "echo {{Value}} {{ServerName}}"
            }));
        var action = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
            $"/api/applications/{catalog.ApplicationId}/actions", new
            {
                label = "Esegui",
                order = 1,
                commandTemplateId = template.GetProperty("id").GetInt32(),
                parameterValues = new Dictionary<string, string> { ["Value"] = "secret-value" },
                requiresConfirmation = true
            }));
        var actionId = action.GetProperty("id").GetInt32();

        _ssh.Result = new SshCommandResult(0, "secret-value on server");
        var idempotencyKey = "run-" + suffix;
        var run = await SendAsync(operatorUser, HttpMethod.Post,
            $"/api/server-applications/{catalog.DeployId}/actions/{actionId}/run",
            body: new { confirm = true }, idempotencyKey: idempotencyKey);
        Assert.Equal(HttpStatusCode.OK, run.StatusCode);
        var runBody = await ReadAsync(run);
        Assert.Equal(0, runBody.GetProperty("exitCode").GetInt32());
        Assert.Contains("secret-value", runBody.GetProperty("output").GetString());

        var serverName = "Topo Server " + suffix;
        Assert.Equal($"echo 'secret-value' '{serverName}'", _ssh.Scripts[^1]);

        var executions = (await ReadAsync(await admin.GetAsync(
                $"/api/command-executions?q=Topo%20App%20{suffix}")))
            .GetProperty("items");
        var audit = executions[0];
        Assert.Equal("Action", audit.GetProperty("kind").GetString());
        Assert.False(audit.TryGetProperty("script", out _));
        Assert.Contains("***", audit.GetProperty("output").GetString());

        var calls = _ssh.Scripts.Count;
        var duplicate = await SendAsync(operatorUser, HttpMethod.Post,
            $"/api/server-applications/{catalog.DeployId}/actions/{actionId}/run",
            body: new { confirm = true }, idempotencyKey: idempotencyKey);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal(calls, _ssh.Scripts.Count);

        var unsafeAction = await SendAsync(admin, HttpMethod.Post,
            $"/api/applications/{catalog.ApplicationId}/actions", new
            {
                label = "Unsafe",
                order = 2,
                customScript = "echo {{Value}}",
                parameterValues = new Dictionary<string, string> { ["Value"] = "$(id)" }
            });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsafeAction.StatusCode);

        var denied = await SendAsync(admin, HttpMethod.Post,
            $"/api/server-applications/{catalog.DeployId}/actions/{actionId}/run");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var deniedList = await SendAsync(admin, HttpMethod.Get, "/api/command-executions");
        Assert.Equal(HttpStatusCode.OK, deniedList.StatusCode);

        var updated = await SendAsync(admin, HttpMethod.Put,
            $"/api/application-actions/{actionId}", new
            {
                label = "Esegui",
                order = 1,
                commandTemplateId = template.GetProperty("id").GetInt32(),
                parameterValues = new Dictionary<string, string> { ["Value"] = "secret-value" },
                requiresConfirmation = true,
                requiresSudo = true
            });
        Assert.Equal(HttpStatusCode.NoContent, updated.StatusCode);
        var configured = await ReadAsync(await admin.GetAsync(
            $"/api/applications/{catalog.ApplicationId}/actions"));
        var stored = configured.EnumerateArray()
            .Single(x => x.GetProperty("id").GetInt32() == actionId);
        Assert.True(stored.GetProperty("requiresSudo").GetBoolean());
    }

    [Fact]
    public async Task Server_os_update_policy_and_override()
    {
        using var admin = await ClientForAsync("os.policy", systemAdmin: true);
        var initial = await ReadAsync(await admin.GetAsync("/api/server-update-policy"));
        Assert.True(initial.GetProperty("enabled").GetBoolean());
        Assert.True(initial.GetProperty("ltsOnly").GetBoolean());

        var update = await SendAsync(admin, HttpMethod.Put, "/api/server-update-policy",
            new { enabled = true, ltsOnly = false });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        var overridePolicy = await SendAsync(admin, HttpMethod.Put,
            $"/api/servers/{seeded.ServerId}/os-update-policy",
            new { ltsOnly = false });
        Assert.Equal(HttpStatusCode.NoContent, overridePolicy.StatusCode);

        var server = await ReadAsync(
            await admin.GetAsync($"/api/servers/{seeded.ServerId}"));
        Assert.False(server.GetProperty("osUpdateLtsOnly").GetBoolean());
        Assert.True(server.TryGetProperty("osUpdateStatus", out _));
        Assert.True(server.TryGetProperty("osEolDate", out _));

        await SendAsync(admin, HttpMethod.Put, "/api/server-update-policy",
            new { enabled = true, ltsOnly = true });
    }

    [Fact]
    public async Task Haproxy_monitoring_choice_is_scoped_to_server_admin()
    {
        using var system = await ClientForAsync("hap.system", systemAdmin: true);
        using var manager = await ClientForAsync("hap.manager");
        using var operatorUser = await ClientForAsync("hap.operator");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(system, seeded.ProviderEnvironmentId,
            "hap.manager", "ServerAdmin", manager);
        await AssignEnvironmentRoleAsync(system, seeded.ProviderEnvironmentId,
            "hap.operator", "ServerOperator", operatorUser);

        int instanceId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var instance = new HaproxyInstance
            {
                ServerId = seeded.ServerId,
                Name = "haproxy-" + suffix,
                BaseUrl = "http://127.0.0.1:5555",
                Transport = "SshForward",
                ApiHost = "127.0.0.1",
                ApiPort = 5555,
                ApiVersion = "auto",
                MonitoringChoice = "Undecided",
                DiscoverySource = "Auto",
                DiscoveryStatus = "Found"
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            instanceId = instance.Id;
        }

        var list = await ReadAsync(await manager.GetAsync(
            $"/api/haproxy/instances?serverId={seeded.ServerId}"));
        var listed = list.EnumerateArray().Single();
        Assert.Equal("Undecided",
            listed.GetProperty("monitoringChoice").GetString());

        var denied = await SendAsync(system, HttpMethod.Put,
            $"/api/haproxy/instances/{instanceId}/monitoring",
            new { choice = "Enabled" });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var operatorDenied = await SendAsync(operatorUser, HttpMethod.Put,
            $"/api/haproxy/instances/{instanceId}/monitoring",
            new { choice = "Enabled" });
        Assert.Equal(HttpStatusCode.Forbidden, operatorDenied.StatusCode);

        var update = await SendAsync(manager, HttpMethod.Put,
            $"/api/haproxy/instances/{instanceId}/monitoring",
            new { choice = "Enabled" });
        Assert.Equal(HttpStatusCode.NoContent, update.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var stored = await db.HaproxyInstances.SingleAsync(
                x => x.Id == instanceId);
            Assert.Equal("Enabled", stored.MonitoringChoice);
            Assert.Equal("CredentialsRequired", stored.DiscoveryStatus);
            Assert.Equal("hap.manager", stored.MonitoringChangedBy);
        }

        var operatorList = await ReadAsync(await operatorUser.GetAsync(
            $"/api/haproxy/instances?serverId={seeded.ServerId}"));
        var operatorListed = operatorList.EnumerateArray().Single();
        Assert.Equal("Enabled",
            operatorListed.GetProperty("monitoringChoice").GetString());

        var managerSecrets = await SendAsync(manager, HttpMethod.Put,
            $"/api/haproxy/instances/{instanceId}/secrets",
            new { password = "secret" });
        Assert.Equal(HttpStatusCode.Forbidden, managerSecrets.StatusCode);

        var systemSecrets = await SendAsync(system, HttpMethod.Put,
            $"/api/haproxy/instances/{instanceId}/secrets",
            new { password = "secret" });
        Assert.Equal(HttpStatusCode.NoContent, systemSecrets.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var cipher = scope.ServiceProvider.GetRequiredService<CredentialCipher>();
            var stored = await db.HaproxyInstances.SingleAsync(
                x => x.Id == instanceId);
            Assert.NotNull(stored.EncryptedPassword);
            Assert.NotEqual("secret", stored.EncryptedPassword);
            Assert.Equal("secret",
                cipher.Decrypt(stored.EncryptedPassword!, stored.PasswordKeyVersion!.Value));
        }

        var settings = await SendAsync(manager, HttpMethod.Put,
            $"/api/haproxy/instances/{instanceId}", new
            {
                name = "haproxy-" + suffix,
                baseUrl = "http://127.0.0.1:5555",
                transport = "SshForward",
                apiHost = "127.0.0.1",
                apiPort = 5555,
                apiVersion = "auto",
                username = "dpapi",
                statsUsername = "",
                caPem = "",
                allowSelfSigned = false,
                serverApplicationId = (int?)null
            });
        Assert.Equal(HttpStatusCode.NoContent, settings.StatusCode);
    }

    [Fact]
    public async Task Haproxy_apply_rate_limit_returns_429()
    {
        using var admin = await ClientForAsync("hap.rate", systemAdmin: true);
        var seeded = await SeedEnvironmentAsync("rate");
        int instanceId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var instance = new HaproxyInstance
            {
                ServerId = seeded.ServerId,
                Name = "haproxy-rate",
                BaseUrl = "http://127.0.0.1:5555",
                Transport = "SshForward",
                ApiHost = "127.0.0.1",
                ApiPort = 5555,
                ApiVersion = "auto",
                MonitoringChoice = "Undecided",
                DiscoverySource = "Auto",
                DiscoveryStatus = "Found"
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            instanceId = instance.Id;
        }

        for (var attempt = 1; attempt <= 11; attempt++)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"/api/haproxy/instances/{instanceId}/config")
            {
                Content = JsonContent.Create(new
                {
                    frontendName = "fe_rate",
                    newFrontend = false,
                    backendName = "be_rate",
                    newBackend = false
                })
            };
            request.Headers.Add("X-CSRF-Token", "csrf");
            request.Headers.Add("Origin", "http://localhost:3000");
            request.Headers.Add("If-Match", "\"1\"");
            using var response = await admin.SendAsync(request);
            if (attempt < 11)
                Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
            else
                Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        }
    }

    [Fact]
    public async Task Haproxy_timestamps_are_serialized_as_utc()
    {
        using var system = await ClientForAsync(
            "hap.utc.system", systemAdmin: true);
        using var manager = await ClientForAsync("hap.utc.manager");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(system, seeded.ProviderEnvironmentId,
            "hap.utc.manager", "ServerAdmin", manager);

        var now = DateTime.UtcNow;
        var bucket = new DateTime(now.Year, now.Month, now.Day, now.Hour,
            now.Minute, 0, DateTimeKind.Utc);
        int instanceId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var instance = new HaproxyInstance
            {
                ServerId = seeded.ServerId,
                Name = "haproxy-" + suffix,
                BaseUrl = "http://127.0.0.1:5555",
                Transport = "SshForward",
                ApiHost = "127.0.0.1",
                ApiPort = 5555,
                ApiVersion = "auto",
                MonitoringChoice = "Enabled",
                DiscoverySource = "Auto",
                DiscoveryStatus = "Found",
                LastSeenAt = bucket,
                LastTestAt = bucket,
                LastRefreshAt = bucket
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            instanceId = instance.Id;
            db.HaproxyMetricSamples.Add(new HaproxyMetricSample
            {
                HaproxyInstanceId = instanceId,
                ResolutionMinutes = 1,
                Bucket = bucket,
                Kind = "frontend",
                Proxy = "public",
                Req = 10
            });
            db.HaproxyProtocolMetricSamples.Add(new HaproxyProtocolMetricSample
            {
                HaproxyInstanceId = instanceId,
                ResolutionMinutes = 1,
                Bucket = bucket,
                Kind = "frontend",
                Proxy = "public",
                H2Req = 3
            });
            db.HaproxyRouteSnapshots.Add(new HaproxyRouteSnapshot
            {
                HaproxyInstanceId = instanceId,
                Frontend = "public",
                Bind = "127.0.0.1:80",
                Host = "example.test",
                Path = "/",
                Backend = "app",
                CollectedAt = bucket
            });
            db.HaproxyServerSnapshots.Add(new HaproxyServerSnapshot
            {
                HaproxyInstanceId = instanceId,
                Backend = "app",
                Server = "node1",
                Address = "10.0.0.1:8080",
                Status = "UP",
                CollectedAt = bucket
            });
            db.HaproxyCertificateSnapshots.Add(new HaproxyCertificateSnapshot
            {
                HaproxyInstanceId = instanceId,
                StorageName = "site.pem",
                Path = "/etc/haproxy/ssl/site.pem",
                Domains = "example.test",
                Issuer = "Example CA",
                Size = 2048,
                CollectedAt = bucket
            });
            await db.SaveChangesAsync();
        }

        var metrics = await ReadAsync(await manager.GetAsync(
            $"/api/haproxy/instances/{instanceId}/metrics?minutes=60&kind=frontend"));
        var point = metrics.EnumerateArray().Single();
        Assert.EndsWith("Z", point.GetProperty("timestamp").GetString());

        var series = await ReadAsync(await manager.GetAsync(
            $"/api/haproxy/instances/{instanceId}/metrics/series?minutes=60&kind=frontend"));
        var seriesPoint = series.EnumerateArray().Single()
            .GetProperty("points").EnumerateArray().Single();
        Assert.EndsWith("Z", seriesPoint.GetProperty("timestamp").GetString());

        var protocol = await ReadAsync(await manager.GetAsync(
            $"/api/haproxy/instances/{instanceId}/protocol?kind=frontend"));
        var protocolRow = protocol.EnumerateArray().Single();
        Assert.EndsWith("Z", protocolRow.GetProperty("bucket").GetString());

        var routes = await ReadAsync(await manager.GetAsync(
            $"/api/haproxy/instances/{instanceId}/routes"));
        Assert.EndsWith("Z", routes.EnumerateArray().Single()
            .GetProperty("collectedAt").GetString());

        var servers = await ReadAsync(await manager.GetAsync(
            $"/api/haproxy/instances/{instanceId}/servers"));
        Assert.EndsWith("Z", servers.EnumerateArray().Single()
            .GetProperty("collectedAt").GetString());

        var instances = await ReadAsync(await manager.GetAsync(
            $"/api/haproxy/instances?serverId={seeded.ServerId}"));
        var instanceRow = instances.EnumerateArray().Single();
        Assert.EndsWith("Z", instanceRow.GetProperty("lastSeenAt").GetString());
        Assert.EndsWith("Z", instanceRow.GetProperty("lastTestAt").GetString());
        Assert.EndsWith("Z",
            instanceRow.GetProperty("lastRefreshAt").GetString());

        var certificates = await ReadAsync(await manager.GetAsync(
            $"/api/haproxy/instances/{instanceId}/certificates"));
        Assert.EndsWith("Z", certificates.EnumerateArray().Single()
            .GetProperty("collectedAt").GetString());
    }

    [Fact]
    public async Task Haproxy_metric_series_marks_backends_no_longer_in_configuration()
    {
        using var system = await ClientForAsync(
            "hap.series.system", systemAdmin: true);
        using var manager = await ClientForAsync("hap.series.manager");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(system, seeded.ProviderEnvironmentId,
            "hap.series.manager", "ServerAdmin", manager);

        var now = DateTime.UtcNow;
        var bucket = new DateTime(now.Year, now.Month, now.Day, now.Hour,
            now.Minute, 0, DateTimeKind.Utc);
        int instanceId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var instance = new HaproxyInstance
            {
                ServerId = seeded.ServerId,
                Name = "haproxy-series-" + suffix,
                BaseUrl = "http://127.0.0.1:5555",
                Transport = "SshForward",
                ApiHost = "127.0.0.1",
                ApiPort = 5555,
                ApiVersion = "auto",
                MonitoringChoice = "Enabled",
                DiscoverySource = "Auto",
                DiscoveryStatus = "Found",
                LastSeenAt = bucket,
                LastTestAt = bucket,
                LastRefreshAt = bucket
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            instanceId = instance.Id;
            foreach (var backend in new[] { "be_active", "be_deleted" })
            {
                db.HaproxyMetricSamples.Add(new HaproxyMetricSample
                {
                    HaproxyInstanceId = instanceId,
                    ResolutionMinutes = 1,
                    Bucket = bucket,
                    Kind = "backend",
                    Proxy = backend,
                    Req = 10
                });
            }
            db.HaproxyRouteSnapshots.Add(new HaproxyRouteSnapshot
            {
                HaproxyInstanceId = instanceId,
                Frontend = "fe_main",
                Bind = "127.0.0.1:80",
                Host = "example.test",
                Path = "/",
                Backend = "be_active",
                CollectedAt = bucket
            });
            db.HaproxyServerSnapshots.Add(new HaproxyServerSnapshot
            {
                HaproxyInstanceId = instanceId,
                Backend = "be_active",
                Server = "node1",
                Address = "10.0.0.1:8080",
                Status = "UP",
                CollectedAt = bucket
            });
            await db.SaveChangesAsync();
        }

        var series = await ReadAsync(await manager.GetAsync(
            $"/api/haproxy/instances/{instanceId}/metrics/series?minutes=60&kind=backend"));
        var rows = series.EnumerateArray()
            .ToDictionary(x => x.GetProperty("proxy").GetString()!);
        Assert.True(rows["be_active"].GetProperty("inConfiguration").GetBoolean());
        Assert.False(rows["be_deleted"].GetProperty("inConfiguration").GetBoolean());
        Assert.NotEmpty(rows["be_deleted"].GetProperty("points").EnumerateArray());

        var summary = await ReadAsync(await manager.GetAsync(
            $"/api/haproxy/instances/{instanceId}/metrics/series?minutes=60&kind=backend&summary=true"));
        var summaryRows = summary.EnumerateArray()
            .ToDictionary(x => x.GetProperty("proxy").GetString()!);
        Assert.False(summaryRows["be_deleted"].GetProperty("inConfiguration").GetBoolean());
        Assert.All(summary.EnumerateArray(), row =>
            Assert.Empty(row.GetProperty("points").EnumerateArray()));
    }

    [Fact]
    public async Task Haproxy_servers_report_reconciled_application_names()
    {
        using var system = await ClientForAsync("hap.app.system", systemAdmin: true);
        using var manager = await ClientForAsync("hap.app.manager");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(system, seeded.ProviderEnvironmentId,
            "hap.app.manager", "ServerAdmin", manager);
        var targetServerId = await AddServerAsync(
            seeded.ProviderEnvironmentId, "hap-app-" + suffix);

        var now = DateTime.UtcNow;
        int instanceId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var checkout = new Application
            {
                Name = "Checkout " + suffix,
                BasePath = "/checkout",
                ListeningOnPort = 8080
            };
            var billing = new Application
            {
                Name = "Billing " + suffix,
                BasePath = "/billing",
                ListeningOnPort = 9090
            };
            db.Applications.AddRange(checkout, billing);
            await db.SaveChangesAsync();
            var checkoutVersion = new ApplicationVersion
            {
                ApplicationId = checkout.Id,
                VersionNumber = "1.0.0"
            };
            var billingVersion = new ApplicationVersion
            {
                ApplicationId = billing.Id,
                VersionNumber = "1.0.0"
            };
            db.ApplicationVersions.AddRange(checkoutVersion, billingVersion);
            await db.SaveChangesAsync();
            db.ServerApplications.Add(new ServerApplication
            {
                ServerId = seeded.ServerId,
                ApplicationVersionId = checkoutVersion.Id,
                ExposedPort = 8080,
                HostPort = 8080
            });
            var billingDeployment = new ServerApplication
            {
                ServerId = targetServerId,
                ApplicationVersionId = billingVersion.Id,
                ExposedPort = 9090,
                HostPort = 9090
            };
            db.ServerApplications.Add(billingDeployment);
            var connection = new ProxyConnection
            {
                SourceServerId = seeded.ServerId,
                TargetServerId = targetServerId,
                Direction = "Outgoing"
            };
            db.ProxyConnections.Add(connection);
            await db.SaveChangesAsync();
            db.ProxyRoutes.Add(new ProxyRoute
            {
                ProxyConnectionId = connection.Id,
                Route = "/billing",
                VirtualHost = "billing.test",
                ListenPort = 9090,
                TargetServerApplicationId = billingDeployment.Id
            });
            var instance = new HaproxyInstance
            {
                ServerId = seeded.ServerId,
                Name = "haproxy-" + suffix,
                BaseUrl = "http://127.0.0.1:5555",
                Transport = "SshForward",
                ApiHost = "127.0.0.1",
                ApiPort = 5555,
                ApiVersion = "auto",
                MonitoringChoice = "Enabled",
                DiscoverySource = "Auto",
                DiscoveryStatus = "Found"
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            instanceId = instance.Id;
            db.HaproxyServerSnapshots.AddRange(
                new HaproxyServerSnapshot
                {
                    HaproxyInstanceId = instanceId,
                    Backend = "checkout",
                    Server = "node1",
                    Address = "10.20.0.1:8080",
                    Status = "UP",
                    CollectedAt = now
                },
                new HaproxyServerSnapshot
                {
                    HaproxyInstanceId = instanceId,
                    Backend = "billing",
                    Server = "node2",
                    Address = "10.20.0.9:9090",
                    Status = "UP",
                    CollectedAt = now
                });
            db.HaproxyRouteSnapshots.Add(new HaproxyRouteSnapshot
            {
                HaproxyInstanceId = instanceId,
                Frontend = "public",
                Bind = "9090",
                Host = "billing.test",
                Path = "/billing",
                Backend = "billing",
                CollectedAt = now
            });
            await db.SaveChangesAsync();
        }

        var servers = await ReadAsync(await manager.GetAsync(
            $"/api/haproxy/instances/{instanceId}/servers"));
        var rows = servers.EnumerateArray()
            .ToDictionary(x => x.GetProperty("backend").GetString()!);

        var checkoutNames = rows["checkout"].GetProperty("applicationNames")
            .EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Equal(["Checkout " + suffix], checkoutNames);

        var billingNames = rows["billing"].GetProperty("applicationNames")
            .EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Equal(["Billing " + suffix], billingNames);
    }

    [Fact]
    public async Task Haproxy_server_action_requires_stats_page()
    {
        using var system = await ClientForAsync("hap.act.system", systemAdmin: true);
        using var manager = await ClientForAsync("hap.act.manager");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(system, seeded.ProviderEnvironmentId,
            "hap.act.manager", "ServerAdmin", manager);

        int instanceId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var instance = new HaproxyInstance
            {
                ServerId = seeded.ServerId,
                Name = "haproxy-" + suffix,
                BaseUrl = "http://127.0.0.1:5555",
                Transport = "SshForward",
                ApiHost = "127.0.0.1",
                ApiPort = 5555,
                ApiVersion = "v3",
                MonitoringChoice = "Enabled",
                DiscoverySource = "Auto",
                DiscoveryStatus = "Found"
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            instanceId = instance.Id;
        }

        var rejected = await SendAsync(manager, HttpMethod.Post,
            $"/api/haproxy/instances/{instanceId}/server-actions",
            new { backend = "be_shop", server = "web01", action = "check-on" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Contains("pagina stats",
            await rejected.Content.ReadAsStringAsync());

        var unknown = await SendAsync(manager, HttpMethod.Post,
            $"/api/haproxy/instances/{instanceId}/server-actions",
            new { backend = "be_shop", server = "web01", action = "reload" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
    }

    [Fact]
    public async Task Haproxy_server_action_succeeds_through_stats_and_is_audited()
    {
        using var system = await ClientForAsync("hap.ok.system", systemAdmin: true);
        using var manager = await ClientForAsync("hap.ok.manager");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(system, seeded.ProviderEnvironmentId,
            "hap.ok.manager", "ServerAdmin", manager);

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
                ServerId = seeded.ServerId,
                Name = "haproxy-ok-" + suffix,
                BaseUrl = "http://127.0.0.1:5555",
                Transport = "Direct",
                ApiHost = "127.0.0.1",
                ApiPort = 5555,
                ApiVersion = "v3",
                StatsBaseUrl = $"http://127.0.0.1:{port}",
                MonitoringChoice = "Enabled",
                DiscoverySource = "Auto",
                DiscoveryStatus = "Found"
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            instanceId = instance.Id;
        }

        try
        {
            var answered = Task.Run(async () =>
            {
                var context = await listener.GetContextAsync();
                context.Response.Headers["Location"] =
                    $"http://127.0.0.1:{port}/;st=DONE";
                context.Response.StatusCode = 303;
                context.Response.Close();
            });

            var response = await SendAsync(manager, HttpMethod.Post,
                $"/api/haproxy/instances/{instanceId}/server-actions",
                new { backend = "be_shop", server = "web01", action = "check-on" });
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            await answered;

            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var audit = await db.AuditEvents.AsNoTracking().SingleAsync(x =>
                x.Action == "haproxy.server-action" && x.TargetId == instanceId);
            Assert.Equal("AdminChange", audit.Kind);
            Assert.Equal("Ok", audit.Outcome);
            Assert.Null(audit.ErrorCode);
            using var detail = JsonDocument.Parse(audit.DetailJson!);
            Assert.Equal("be_shop",
                detail.RootElement.GetProperty("backend").GetString());
            Assert.Equal("web01",
                detail.RootElement.GetProperty("server").GetString());
            Assert.Equal("check-on",
                detail.RootElement.GetProperty("action").GetString());
        }
        finally
        {
            listener.Stop();
            listener.Close();
        }
    }




    [Fact]
    public async Task Haproxy_global_metrics_routes_overview_and_protocol_live()
    {
        using var system = await ClientForAsync("hap.p6.system", systemAdmin: true);
        using var manager = await ClientForAsync("hap.p6.manager");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(system, seeded.ProviderEnvironmentId,
            "hap.p6.manager", "ServerAdmin", manager);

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
                ServerId = seeded.ServerId,
                Name = "p6-" + suffix,
                BaseUrl = "https://127.0.0.1:5555",
                Transport = "Direct",
                ApiHost = "127.0.0.1",
                ApiPort = 5555,
                ApiVersion = "v3",
                Username = "admin",
                EncryptedPassword = "x",
                StatsBaseUrl = $"http://127.0.0.1:{port}",
                MonitoringChoice = "Enabled"
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            instanceId = instance.Id;
            var now = DateTime.UtcNow;
            db.HaproxyRouteSnapshots.Add(new HaproxyRouteSnapshot
            {
                HaproxyInstanceId = instance.Id,
                Frontend = "fe_p6",
                Bind = ":443",
                Mode = "http",
                Host = "p6.example",
                Path = "/",
                Backend = "be_p6",
                CollectedAt = now
            });
            db.HaproxyServerSnapshots.Add(new HaproxyServerSnapshot
            {
                HaproxyInstanceId = instance.Id,
                Backend = "be_p6",
                Server = "srv_p6",
                Address = "10.0.0.1:8080",
                Status = "UP",
                Weight = 1,
                CollectedAt = now
            });
            for (var i = 0; i < 130; i++)
            {
                db.HaproxyMetricSamples.Add(new HaproxyMetricSample
                {
                    HaproxyInstanceId = instance.Id,
                    ResolutionMinutes = 1,
                    Bucket = now.AddMinutes(-i),
                    Kind = "server",
                    Proxy = "be_p6",
                    Server = "srv_p6",
                    Status = "UP",
                    Req = i * 10,
                    H4xx = 0,
                    H5xx = 0,
                    Bin = 0,
                    Bout = 0,
                    Scur = 1,
                    Qcur = 0,
                    Rtime = 5,
                    Ctime = 1,
                    Ttime = 1,
                    Qtime = 0
                });
            }
            await db.SaveChangesAsync();
        }

        var cache = _factory.Services.GetRequiredService<HaproxyMetricsCache>();
        cache.Set(instanceId, new HaproxyLiveSnapshot(
            DateTime.UtcNow,
            [new HaproxyLiveSeries("server", "be_p6", "srv_p6", "UP", "UP",
                1, 0, 0, 1, 0, 0, 1, 5, 1, 1, 0, 0)],
            null));

        try
        {
            var answered = Task.Run(async () =>
            {
                var context = await listener.GetContextAsync();
                context.Response.StatusCode = 200;
                context.Response.ContentType = "text/csv";
                var bytes = Encoding.UTF8.GetBytes(
                    "# pxname,svname,status\nbe_p6,srv_p6,UP\n");
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            });

            var overview = await ReadAsync(await manager.GetAsync(
                "/api/haproxy/overview/live"));
            Assert.Single(overview.EnumerateArray());

            var routes = await ReadAsync(await manager.GetAsync(
                "/api/haproxy/routes"));
            Assert.Single(routes.EnumerateArray());

            var servers = await ReadAsync(await manager.GetAsync(
                "/api/haproxy/servers"));
            Assert.Single(servers.EnumerateArray());

            var metrics = await ReadAsync(await manager.GetAsync(
                "/api/haproxy/overview?range=1440"));
            var metricItems = metrics.EnumerateArray().ToList();
            Assert.Single(metricItems);
            Assert.True(metricItems[0].GetProperty("points")
                .EnumerateArray().Count() <= 100);

            var csv = await manager.GetAsync(
                $"/api/haproxy/instances/{instanceId}/protocol/live");
            Assert.True(csv.IsSuccessStatusCode,
                await csv.Content.ReadAsStringAsync());
            var live = await csv.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Contains("pxname",
                live.GetProperty("columns").EnumerateArray()
                    .Select(x => x.GetString()));
            Assert.NotEmpty(live.GetProperty("rows").EnumerateArray());
            await answered;
        }
        finally
        {
            listener.Stop();
            listener.Close();
        }
    }





    [HaproxyLiveFact]
    public async Task Haproxy_change_plan_live_double_apply_rollback_and_drift()
    {
        var url = Environment.GetEnvironmentVariable("HAPROXY_TEST_URL")!;
        var auth = Environment.GetEnvironmentVariable("HAPROXY_TEST_AUTH")
                   ?? "admin:local-test";
        var split = auth.Split(':', 2);
        using var system = await ClientForAsync("hap.live.system", systemAdmin: true);
        using var admin = await ClientForAsync("hap.live.admin");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(system, seeded.ProviderEnvironmentId,
            "hap.live.admin", "ServerAdmin", admin);

        int instanceId;
        HaproxyInstance instance;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var cipher = scope.ServiceProvider.GetRequiredService<CredentialCipher>();
            var (secret, version) = cipher.Encrypt(split[1]);
            instance = new HaproxyInstance
            {
                ServerId = seeded.ServerId,
                Name = "live-" + suffix,
                BaseUrl = url,
                Transport = "Direct",
                ApiVersion = "v3",
                Username = split[0],
                EncryptedPassword = secret,
                PasswordKeyVersion = version,
                MonitoringChoice = "Enabled"
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            instanceId = instance.Id;
        }

        HaproxyClient client;
        using (var scope = _factory.Services.CreateScope())
        {
            var factory = scope.ServiceProvider.GetRequiredService<HaproxyClientFactory>();
            var server = await scope.ServiceProvider
                .GetRequiredService<InfraOrgItDbContext>().Servers
                .SingleAsync(x => x.Id == seeded.ServerId);
            client = await factory.CreateAsync(instance, server, CancellationToken.None);
        }
        await using (client)
        {
            var current = await client.GetRawConfigurationAsync(CancellationToken.None);
            var preview = await SendWithMatchAsync(admin, HttpMethod.Post,
                $"/api/haproxy/instances/{instanceId}/raw/changes/preview",
                new { raw = current.Raw }, current.ConfigurationVersion!.Value.ToString());
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            var previewBody = await ReadAsync(preview);
            var planId = previewBody.GetProperty("planId").GetInt32();

            using (var applied = await SendAsync(admin, HttpMethod.Post,
                       $"/api/haproxy/changes/{planId}/apply"))
                Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
            using (var again = await SendAsync(admin, HttpMethod.Post,
                       $"/api/haproxy/changes/{planId}/apply"))
                Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);

            var snapshots = await ReadAsync(await admin.GetAsync(
                $"/api/haproxy/snapshots?instanceId={instanceId}"));
            var pre = snapshots.EnumerateArray()
                .First(x => x.GetProperty("reason").GetString() == "Pre-apply");
            var snapshotId = pre.GetProperty("id").GetInt32();
            var rollbackVersion = (await client.GetRawConfigurationAsync(
                CancellationToken.None)).ConfigurationVersion!.Value;
            using (var rolled = await SendWithMatchAsync(admin, HttpMethod.Post,
                       $"/api/haproxy/snapshots/{snapshotId}/rollback",
                       new { }, rollbackVersion.ToString()))
                Assert.Equal(HttpStatusCode.OK, rolled.StatusCode);

            var beforeDrift = await client.GetRawConfigurationAsync(CancellationToken.None);
            var driftPreview = await SendWithMatchAsync(admin, HttpMethod.Post,
                $"/api/haproxy/instances/{instanceId}/raw/changes/preview",
                new { raw = beforeDrift.Raw }, beforeDrift.ConfigurationVersion!.Value.ToString());
            var driftBody = await ReadAsync(driftPreview);
            var driftPlanId = driftBody.GetProperty("planId").GetInt32();
            await client.ApplyRawConfigurationAsync(
                beforeDrift.Raw + "\n# drift " + suffix + "\n",
                CancellationToken.None, beforeDrift.ConfigurationVersion.Value);
            using (var drift = await SendAsync(admin, HttpMethod.Post,
                       $"/api/haproxy/changes/{driftPlanId}/apply"))
                Assert.Equal(HttpStatusCode.Conflict, drift.StatusCode);
        }
    }

    [Fact]
    public async Task Haproxy_change_plan_rbac_expiry_creator_and_double_apply()
    {
        using var system = await ClientForAsync("hap.plan.system", systemAdmin: true);
        using var admin = await ClientForAsync("hap.plan.admin");
        using var operatorUser = await ClientForAsync("hap.plan.operator");
        using var none = await ClientForAsync("hap.plan.none");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(system, seeded.ProviderEnvironmentId,
            "hap.plan.admin", "ServerAdmin", admin);
        await AssignEnvironmentRoleAsync(system, seeded.ProviderEnvironmentId,
            "hap.plan.operator", "ServerOperator", operatorUser);

        int instanceId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var instance = new HaproxyInstance
            {
                ServerId = seeded.ServerId,
                Name = "plan-" + suffix,
                BaseUrl = "http://127.0.0.1:1",
                Transport = "Direct",
                ApiVersion = "v3",
                Username = "admin",
                EncryptedPassword = "x",
                MonitoringChoice = "Enabled"
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            instanceId = instance.Id;
        }

        using (var hidden = await SendAsync(none, HttpMethod.Post,
                   $"/api/haproxy/instances/{instanceId}/changes/preview", new { }))
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using (var forbidden = await SendAsync(operatorUser, HttpMethod.Post,
                   $"/api/haproxy/instances/{instanceId}/changes/preview", new { }))
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using (var noVersion = await SendAsync(admin, HttpMethod.Post,
                   $"/api/haproxy/instances/{instanceId}/changes/preview", new { }))
            Assert.Equal(HttpStatusCode.BadRequest, noVersion.StatusCode);

        int otherPlan;
        int expiredPlan;
        int appliedPlan;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var cipher = scope.ServiceProvider.GetRequiredService<CredentialCipher>();
            var encrypted = cipher.Encrypt("{}");
            HaproxyChangePlan Plan(string createdBy, DateTime expires,
                string status) => new()
            {
                HaproxyInstanceId = instanceId,
                CreatedBy = createdBy,
                ExpiresAt = expires,
                BaseVersion = 1,
                InputCiphertext = encrypted.Ciphertext,
                InputKeyVersion = encrypted.KeyVersion,
                Status = status
            };
            var other = Plan("other-user", DateTime.UtcNow.AddMinutes(5), "Pending");
            var expired = Plan("hap.plan.admin", DateTime.UtcNow.AddMinutes(-1), "Pending");
            var applied = Plan("hap.plan.admin", DateTime.UtcNow.AddMinutes(5), "Applied");
            applied.AppliedAt = DateTime.UtcNow;
            db.HaproxyChangePlans.AddRange(other, expired, applied);
            await db.SaveChangesAsync();
            otherPlan = other.Id;
            expiredPlan = expired.Id;
            appliedPlan = applied.Id;
        }

        using (var other = await SendAsync(admin, HttpMethod.Post,
                   $"/api/haproxy/changes/{otherPlan}/apply", new { }))
            Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
        using (var expired = await SendAsync(admin, HttpMethod.Post,
                   $"/api/haproxy/changes/{expiredPlan}/apply", new { }))
            Assert.Equal(HttpStatusCode.Conflict, expired.StatusCode);
        using (var applied = await SendAsync(admin, HttpMethod.Post,
                   $"/api/haproxy/changes/{appliedPlan}/apply", new { }))
            Assert.Equal(HttpStatusCode.Conflict, applied.StatusCode);
    }

    [Fact]
    public async Task Haproxy_snapshots_rbac_and_version_order()
    {
        using var system = await ClientForAsync("hap.snap.system", systemAdmin: true);
        using var admin = await ClientForAsync("hap.snap.admin");
        using var operatorUser = await ClientForAsync("hap.snap.operator");
        using var none = await ClientForAsync("hap.snap.none");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(system, seeded.ProviderEnvironmentId,
            "hap.snap.admin", "ServerAdmin", admin);
        await AssignEnvironmentRoleAsync(system, seeded.ProviderEnvironmentId,
            "hap.snap.operator", "ServerOperator", operatorUser);

        int instanceId;
        int snapshotId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var cipher = scope.ServiceProvider.GetRequiredService<CredentialCipher>();
            var instance = new HaproxyInstance
            {
                ServerId = seeded.ServerId,
                Name = "snapshot-" + suffix,
                BaseUrl = "http://127.0.0.1:1",
                Transport = "Direct",
                ApiVersion = "v3",
                Username = "admin",
                EncryptedPassword = "x",
                MonitoringChoice = "Enabled"
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            var raw = cipher.Encrypt("global\n");
            var snapshot = new HaproxyConfigSnapshot
            {
                HaproxyInstanceId = instance.Id,
                CreatedBy = "test",
                ConfigurationVersion = 1,
                RawCiphertext = raw.Ciphertext,
                RawKeyVersion = raw.KeyVersion,
                Reason = "Test"
            };
            db.HaproxyConfigSnapshots.Add(snapshot);
            await db.SaveChangesAsync();
            instanceId = instance.Id;
            snapshotId = snapshot.Id;
        }

        using (var hidden = await SendAsync(none, HttpMethod.Get,
                   $"/api/haproxy/snapshots?instanceId={instanceId}"))
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);

        using (var listed = await SendAsync(admin, HttpMethod.Get,
                   $"/api/haproxy/snapshots?instanceId={instanceId}"))
        {
            Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
            var items = await ReadAsync(listed);
            Assert.Single(items.EnumerateArray());
            Assert.False(items.EnumerateArray().First()
                .TryGetProperty("raw", out _));
        }

        using (var noVersion = await SendAsync(admin, HttpMethod.Post,
                   $"/api/haproxy/snapshots/{snapshotId}/rollback"))
            Assert.Equal(HttpStatusCode.BadRequest, noVersion.StatusCode);

        using (var forbidden = await SendAsync(operatorUser, HttpMethod.Post,
                   $"/api/haproxy/snapshots/{snapshotId}/rollback"))
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task Haproxy_certificate_adoption_stores_only_public_certificate()
    {
        using var system = await ClientForAsync("hap.adopt.system", systemAdmin: true);
        using var admin = await ClientForAsync("hap.adopt.admin");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(system, seeded.ProviderEnvironmentId,
            "hap.adopt.admin", "ServerAdmin", admin);

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=adopt.example", rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("adopt.example");
        request.CertificateExtensions.Add(san.Build());
        using var certificate = request.CreateSelfSigned(
            DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(30));
        var storagePem = certificate.ExportCertificatePem() + "\n" +
                         rsa.ExportPkcs8PrivateKeyPem();
        var publicPem = certificate.ExportCertificatePem();
        var thumbprint = Convert.ToHexString(
            SHA256.HashData(certificate.RawData)).ToLowerInvariant();

        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        int instanceId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var cipher = scope.ServiceProvider.GetRequiredService<CredentialCipher>();
            var (ciphertext, version) = cipher.Encrypt("secret");
            var instance = new HaproxyInstance
            {
                ServerId = seeded.ServerId,
                Name = "adopt-" + suffix,
                BaseUrl = $"http://127.0.0.1:{port}",
                Transport = "Direct",
                ApiVersion = "v3",
                Username = "admin",
                EncryptedPassword = ciphertext,
                PasswordKeyVersion = version,
                MonitoringChoice = "Enabled"
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            instanceId = instance.Id;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var context = await listener.GetContextAsync();
                    var path = context.Request.Url?.AbsolutePath ?? "";
                    var body = path.Contains("/storage/ssl_certificates/",
                        StringComparison.Ordinal)
                        ? storagePem
                        : "{\"api\":{\"version\":\"v3.0\"}}";
                    context.Response.StatusCode = 200;
                    context.Response.ContentType = path.Contains(
                        "/storage/ssl_certificates/", StringComparison.Ordinal)
                        ? "application/x-pem-file"
                        : "application/json";
                    await context.Response.OutputStream.WriteAsync(
                        Encoding.UTF8.GetBytes(body));
                    context.Response.Close();
                }
            }
            catch (HttpListenerException)
            {
                // stopped at the end of the test
            }
        });

        try
        {
            var first = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
                $"/api/haproxy/instances/{instanceId}/certificates/app.pem/adopt"));
            var certificateId = first.GetProperty("certificateId").GetInt32();
            Assert.True(first.GetProperty("created").GetBoolean());
            Assert.Equal(thumbprint,
                first.GetProperty("thumbprint").GetString());

            var second = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
                $"/api/haproxy/instances/{instanceId}/certificates/app.pem/adopt"));
            Assert.False(second.GetProperty("created").GetBoolean());
            Assert.Equal(certificateId,
                second.GetProperty("certificateId").GetInt32());

            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            Assert.Single(await db.Certificates
                .Where(x => x.Thumbprint == thumbprint).ToListAsync());
            var stored = await db.CertificateVersions
                .SingleAsync(x => x.CertificateId == certificateId);
            Assert.DoesNotContain("PRIVATE KEY", stored.Pem);
            Assert.Equal(publicPem.Trim(), stored.Pem.Trim());
            Assert.False(await db.CertificateKeys
                .AnyAsync(x => x.CertificateId == certificateId));
            var adopted = await db.Certificates.AsNoTracking()
                .SingleAsync(x => x.Id == certificateId);
            Assert.False(adopted.HasPrivateKey);
            var audit = await db.AuditEvents.AsNoTracking()
                .Where(x => x.Action == "haproxy.certificate.adopt" &&
                            x.TargetId == instanceId)
                .OrderByDescending(x => x.Id)
                .FirstAsync();
            Assert.DoesNotContain("PRIVATE KEY", audit.DetailJson!);
        }
        finally
        {
            listener.Stop();
            listener.Close();
        }
    }

    [Fact]
    public async Task Haproxy_instances_can_be_created_listed_and_deleted()
    {
        using var system = await ClientForAsync("hap.p5.system", systemAdmin: true);
        using var manager = await ClientForAsync("hap.p5.manager");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(system, seeded.ProviderEnvironmentId,
            "hap.p5.manager", "ServerAdmin", manager);

        var createBody = new
        {
            serverId = seeded.ServerId,
            name = "p5-" + suffix,
            baseUrl = "https://127.0.0.1:5555",
            transport = "SshForward",
            apiHost = "127.0.0.1",
            apiPort = 5555,
            apiVersion = "auto",
            username = "",
            statsUsername = "",
            statsBaseUrl = "",
            caPem = "",
            allowSelfSigned = true,
            serverApplicationId = (int?)null,
            clusterId = (int?)null
        };

        int firstId;
        using (var response = await SendAsync(manager, HttpMethod.Post,
                   "/api/haproxy/instances", createBody))
        {
            Assert.True(response.IsSuccessStatusCode,
                await response.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var created = await ReadAsync(response);
            firstId = created.GetProperty("id").GetInt32();
            Assert.Equal(JsonValueKind.Null,
                created.GetProperty("monitoringChangedAt").ValueKind);
        }

        using (var second = await SendAsync(manager, HttpMethod.Post,
                   "/api/haproxy/instances", createBody))
        {
            Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        }

        var listed = await ReadAsync(await manager.GetAsync(
            $"/api/haproxy/instances?serverId={seeded.ServerId}"));
        var items = listed.EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.All(items, item =>
            Assert.True(item.TryGetProperty("monitoringChangedAt", out _)));

        var discovery = await ReadAsync(await manager.GetAsync("/api/haproxy/discovery"));
        Assert.Equal(2, discovery.EnumerateArray().Count());

        using (var deleted = await SendAsync(manager, HttpMethod.Delete,
                   $"/api/haproxy/instances/{firstId}"))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        using (var missing = await SendAsync(manager, HttpMethod.Delete,
                   $"/api/haproxy/instances/{firstId}"))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Haproxy_route_by_natural_key_returns_not_found_for_stale_key()
    {
        using var system = await ClientForAsync("hap.route.system", systemAdmin: true);
        using var admin = await ClientForAsync("hap.route.admin");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(system, seeded.ProviderEnvironmentId,
            "hap.route.admin", "ServerAdmin", admin);

        int instanceId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var instance = new HaproxyInstance
            {
                ServerId = seeded.ServerId,
                Name = "haproxy-route-" + suffix,
                BaseUrl = "http://127.0.0.1:1",
                Transport = "Direct",
                ApiVersion = "v3",
                Username = "admin",
                EncryptedPassword = "x",
                MonitoringChoice = "Enabled"
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            db.HaproxyRouteSnapshots.Add(new HaproxyRouteSnapshot
            {
                HaproxyInstanceId = instance.Id,
                Frontend = "fe_app",
                Bind = ":443",
                Mode = "http",
                Host = "app.example",
                Path = "/",
                Backend = "be_app",
                IsDefault = false,
                CollectedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
            instanceId = instance.Id;
        }

        var wrongKey = new
        {
            frontend = "fe_app",
            bind = ":443",
            mode = "http",
            host = "other.example",
            path = "/",
            backend = "be_app",
            isDefault = false,
            rawCondition = (string?)null
        };
        var put = await SendWithMatchAsync(admin, HttpMethod.Put,
            $"/api/haproxy/instances/{instanceId}/routes",
            new
            {
                key = wrongKey,
                input = new { host = "other.example", path = "/", backendName = "be_app" }
            }, "1");
        Assert.Equal(HttpStatusCode.NotFound, put.StatusCode);

        var delete = await SendWithMatchAsync(admin, HttpMethod.Delete,
            $"/api/haproxy/instances/{instanceId}/routes", wrongKey, "1");
        Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);
    }

    [Fact]
    public async Task Haproxy_raw_validate_hides_the_parser_message_and_audits()
    {
        using var system = await ClientForAsync("hap.raw.system", systemAdmin: true);
        using var admin = await ClientForAsync("hap.raw.admin");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(system, seeded.ProviderEnvironmentId,
            "hap.raw.admin", "ServerAdmin", admin);

        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        int instanceId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var cipher = scope.ServiceProvider.GetRequiredService<CredentialCipher>();
            var (ciphertext, version) = cipher.Encrypt("secret");
            var instance = new HaproxyInstance
            {
                ServerId = seeded.ServerId,
                Name = "haproxy-raw-" + suffix,
                BaseUrl = $"http://127.0.0.1:{port}",
                Transport = "Direct",
                ApiVersion = "v3",
                Username = "admin",
                EncryptedPassword = ciphertext,
                PasswordKeyVersion = version,
                MonitoringChoice = "Enabled"
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            instanceId = instance.Id;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var context = await listener.GetContextAsync();
                    var path = context.Request.Url?.AbsolutePath ?? "";
                    var isRaw = path == "/v3/services/haproxy/configuration/raw";
                    var (status, body) = (path, context.Request.HttpMethod) switch
                    {
                        ("/v3/info", _) => (200, "{\"api\":{\"version\":\"v3.0\"}}"),
                        (var p, "GET") when p == "/v3/services/haproxy/configuration/raw" =>
                            (200, "global\n"),
                        ("/v3/services/haproxy/configuration/version", _) => (200, "1"),
                        _ when isRaw => (400, "{\"message\":\"unknown normalizer\"}"),
                        _ => (404, "{}")
                    };
                    context.Response.StatusCode = status;
                    var bytes = Encoding.UTF8.GetBytes(body);
                    context.Response.ContentType = "application/json";
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
            }
            catch (HttpListenerException)
            {
                // listener stopped at the end of the test
            }
        });

        try
        {
            var response = await SendAsync(admin, HttpMethod.Post,
                $"/api/haproxy/instances/{instanceId}/raw/validate",
                new { raw = "global\n" });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync();
            Assert.Contains("Configurazione HAProxy non valida.", text);
            Assert.DoesNotContain("unknown normalizer", text);

            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var audit = await db.AuditEvents.AsNoTracking().SingleAsync(x =>
                x.Action == "haproxy.config.invalid" && x.TargetId == instanceId);
            Assert.Equal("Error", audit.Outcome);
            Assert.Equal("invalid_config", audit.ErrorCode);
            Assert.Contains("unknown normalizer", audit.DetailJson!);
        }
        finally
        {
            listener.Stop();
            listener.Close();
        }
    }

    [Fact]
    public async Task Haproxy_refresh_failure_stores_only_generic_details()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        int instanceId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var cipher = scope.ServiceProvider.GetRequiredService<CredentialCipher>();
            var (ciphertext, version) = cipher.Encrypt("secret");
            var instance = new HaproxyInstance
            {
                ServerId = seeded.ServerId,
                Name = "haproxy-refresh-" + suffix,
                BaseUrl = "http://127.0.0.1:1",
                Transport = "Direct",
                ApiVersion = "v3",
                Username = "admin",
                EncryptedPassword = ciphertext,
                PasswordKeyVersion = version,
                MonitoringChoice = "Enabled"
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            instanceId = instance.Id;
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var runner = scope.ServiceProvider.GetRequiredService<HaproxyRefreshRunner>();
            await Assert.ThrowsAnyAsync<Exception>(
                () => runner.RefreshAsync(instanceId, CancellationToken.None));
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var instance = await db.HaproxyInstances.AsNoTracking()
                .SingleAsync(x => x.Id == instanceId);
            Assert.Equal("Aggiornamento non riuscito.", instance.LastRefreshDetail);
            Assert.Equal("Test di connessione non riuscito.", instance.LastTestDetail);
            Assert.Equal("Unreachable", instance.DiscoveryStatus);
            Assert.DoesNotContain("127.0.0.1", instance.LastRefreshDetail!);
        }
    }

    [Fact]
    public async Task Haproxy_metrics_runner_skips_desktop_relay_instances()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        int instanceId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var instance = new HaproxyInstance
            {
                ServerId = seeded.ServerId,
                Name = "haproxy-relay-" + suffix,
                BaseUrl = "http://127.0.0.1:1",
                Transport = "DesktopRelay",
                ApiVersion = "v3",
                Username = "admin",
                EncryptedPassword = "x",
                MonitoringChoice = "Enabled"
            };
            db.HaproxyInstances.Add(instance);
            await db.SaveChangesAsync();
            instanceId = instance.Id;
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var runner = scope.ServiceProvider.GetRequiredService<HaproxyMetricsRunner>();
            await runner.TickAsync(CancellationToken.None);
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            Assert.False(await db.HaproxyMetricSamples
                .AnyAsync(x => x.HaproxyInstanceId == instanceId));
            var instance = await db.HaproxyInstances.AsNoTracking()
                .SingleAsync(x => x.Id == instanceId);
            Assert.Null(instance.LastRefreshAt);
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

    [Fact]
    public async Task Server_os_update_check_runs_manually_in_background()
    {
        using var admin = await ClientForAsync("os.manual", systemAdmin: true);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        using var manager = await ClientForAsync("os.manager");
        await AssignEnvironmentRoleAsync(admin, seeded.ProviderEnvironmentId,
            "os.manager", "ServerAdmin", manager);
        var credential = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
            "/api/server-credentials", new
            {
                name = "Credenziale OS " + suffix,
                username = "root",
                authType = "Password",
                secret = "secret"
            }));
        var assign = await SendAsync(admin, HttpMethod.Put,
            $"/api/servers/{seeded.ServerId}/ssh",
            new
            {
                credentialId = credential.GetProperty("id").GetInt32(),
                sshPort = 22
            });
        Assert.Equal(HttpStatusCode.NoContent, assign.StatusCode);

        _ssh.Result = new SshCommandResult(0,
            "PRETTY_NAME=\"Ubuntu 22.04.4 LTS\"\nID=ubuntu\nVERSION_ID=\"22.04\"\n"
            + "__INFRAORGIT_OS__\nNo new release found");

        var start = await SendAsync(manager, HttpMethod.Post,
            $"/api/servers/{seeded.ServerId}/os-update-check", new { });
        var startText = await start.Content.ReadAsStringAsync();
        Assert.True(start.StatusCode == HttpStatusCode.OK, startText);

        JsonElement? checkedServer = null;
        for (var attempt = 0; attempt < 50; attempt += 1)
        {
            var server = await ReadAsync(
                await manager.GetAsync($"/api/servers/{seeded.ServerId}"));
            if (server.GetProperty("osUpdateCheckedAt").ValueKind
                == JsonValueKind.String)
            {
                checkedServer = server;
                break;
            }
            await Task.Delay(100);
        }

        Assert.NotNull(checkedServer);
        Assert.Equal("Ok",
            checkedServer.Value.GetProperty("osUpdateStatus").GetString());
        Assert.Equal("24.04",
            checkedServer.Value.GetProperty("osUpdateTarget").GetString());
        Assert.Equal("Ubuntu 22.04.4 LTS",
            checkedServer.Value.GetProperty("osName").GetString());
        Assert.Equal("Ubuntu 22.04.4 LTS",
            checkedServer.Value.GetProperty("operatingSystem").GetString());
        Assert.NotNull(_ssh.Servers[^1].Credential);
    }

    [Fact]
    public async Task Database_query_runs_read_only_and_is_audited()
    {
        using var admin = await ClientForAsync("query.admin", systemAdmin: true);
        using var operatorUser = await ClientForAsync("query.operator");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        var catalog = await SeedCatalogAsync(seeded.ServerId, suffix);
        await AssignEnvironmentRoleAsync(admin, seeded.ProviderEnvironmentId,
            "query.operator", "ServerOperator", operatorUser);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            var application = await db.Applications.SingleAsync(
                x => x.Id == catalog.ApplicationId);
            application.Type = "MySql";
            await db.SaveChangesAsync();
        }

        _ssh.Result = new SshCommandResult(0, "1");
        var run = await SendAsync(operatorUser, HttpMethod.Post,
            $"/api/server-applications/{catalog.DeployId}/query",
            new { query = "SELECT 1", database = "app" });
        var runText = await run.Content.ReadAsStringAsync();
        Assert.True(run.StatusCode == HttpStatusCode.OK, runText);
        var body = await ReadAsync(run);
        Assert.Equal("MySql", body.GetProperty("engine").GetString());
        Assert.Equal("1", body.GetProperty("output").GetString());
        var script = _ssh.Scripts[^1];
        Assert.Contains("mysql --batch", script);
        var encoded = script.Split('\'')[1];
        var payload = System.Text.Encoding.UTF8.GetString(
            Convert.FromBase64String(encoded));
        Assert.StartsWith("START TRANSACTION READ ONLY;", payload);

        var calls = _ssh.Scripts.Count;
        var write = await SendAsync(operatorUser, HttpMethod.Post,
            $"/api/server-applications/{catalog.DeployId}/query",
            new { query = "DELETE FROM users" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, write.StatusCode);
        Assert.Equal(calls, _ssh.Scripts.Count);

        var audits = (await ReadAsync(await admin.GetAsync(
                $"/api/command-executions?q=Topo%20App%20{suffix}")))
            .GetProperty("items");
        Assert.Equal("Query", audits[0].GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Command_executions_page_and_sort_server_side()
    {
        using var admin = await ClientForAsync("exec.page", systemAdmin: true);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var label = "Audit " + suffix;
        var started = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            db.CommandExecutions.AddRange(
                new CommandExecution
                {
                    Username = "carl", ServerName = "srv", Kind = "Console",
                    Label = label, StartedAt = started.AddMinutes(2)
                },
                new CommandExecution
                {
                    Username = "alice", ServerName = "srv", Kind = "Console",
                    Label = label, StartedAt = started.AddMinutes(1)
                },
                new CommandExecution
                {
                    Username = "bob", ServerName = "srv", Kind = "Console",
                    Label = label, StartedAt = started
                });
            await db.SaveChangesAsync();
        }

        var first = await ReadAsync(await admin.GetAsync(
            $"/api/command-executions?q=Audit%20{suffix}&pageSize=2&sort=username"));
        Assert.Equal(3, first.GetProperty("total").GetInt32());
        var firstItems = first.GetProperty("items");
        Assert.Equal(2, firstItems.GetArrayLength());
        Assert.Equal("alice", firstItems[0].GetProperty("username").GetString());
        Assert.Equal("bob", firstItems[1].GetProperty("username").GetString());

        var second = await ReadAsync(await admin.GetAsync(
            $"/api/command-executions?q=Audit%20{suffix}&pageSize=2&page=2&sort=username"));
        var secondItems = second.GetProperty("items");
        Assert.Equal(1, secondItems.GetArrayLength());
        Assert.Equal("carl", secondItems[0].GetProperty("username").GetString());
    }

    [Fact]
    public async Task Reachability_run_uses_ssh_and_audits()
    {
        using var admin = await ClientForAsync("reach.admin", systemAdmin: true);
        using var operatorUser = await ClientForAsync("reach.operator");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(admin, seeded.ProviderEnvironmentId,
            "reach.operator", "ServerOperator", operatorUser);

        var test = await SendAsync(admin, HttpMethod.Post, "/api/reachability-tests", new
        {
            hostname = "example.com",
            port = 443,
            description = "Web"
        });
        Assert.Equal(HttpStatusCode.OK, test.StatusCode);

        _ssh.Result = new SshCommandResult(0, "");
        var run = await SendAsync(operatorUser, HttpMethod.Post,
            $"/api/servers/{seeded.ServerId}/reachability-tests/run");
        Assert.Equal(HttpStatusCode.OK, run.StatusCode);
        var results = await ReadAsync(run);
        Assert.Equal(1, results.GetArrayLength());
        Assert.True(results[0].GetProperty("reachable").GetBoolean());
        Assert.Contains("/dev/tcp/example.com/443", _ssh.Scripts[^1]);

        var denied = await SendAsync(admin, HttpMethod.Post,
            $"/api/servers/{seeded.ServerId}/reachability-tests/run");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var invalid = await SendAsync(admin, HttpMethod.Post, "/api/reachability-tests", new
        {
            hostname = "bad host",
            port = 80,
            description = ""
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);

        var executions = (await ReadAsync(await admin.GetAsync(
                "/api/command-executions?kind=Reachability")))
            .GetProperty("items");
        Assert.Contains(executions.EnumerateArray(),
            item => item.GetProperty("kind").GetString() == "Reachability");
    }

    [Fact]
    public async Task Server_jump_host_is_validated_and_exposed()
    {
        using var admin = await ClientForAsync("jump.admin", systemAdmin: true);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(admin, seeded.ProviderEnvironmentId,
            "jump.admin", "ServerAdmin", admin);

        var first = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/servers", new
        {
            providerEnvironmentId = seeded.ProviderEnvironmentId,
            name = "jump-a-" + suffix,
            ipAddress = "10.0.0.1",
            hostname = "jump-a-" + suffix,
            sshPort = 22
        }));
        var second = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/servers", new
        {
            providerEnvironmentId = seeded.ProviderEnvironmentId,
            name = "target-" + suffix,
            ipAddress = "10.0.0.2",
            hostname = "target-" + suffix,
            sshPort = 22
        }));
        var firstId = first.GetProperty("id").GetInt32();
        var secondId = second.GetProperty("id").GetInt32();

        var update = await SendAsync(admin, HttpMethod.Put, $"/api/servers/{secondId}", new
        {
            providerEnvironmentId = seeded.ProviderEnvironmentId,
            name = "target-" + suffix,
            ipAddress = "10.0.0.2",
            hostname = "target-" + suffix,
            sshPort = 22,
            jumpServerId = firstId
        });
        Assert.Equal(HttpStatusCode.NoContent, update.StatusCode);

        var detail = await ReadAsync(await admin.GetAsync($"/api/servers/{secondId}"));
        Assert.Equal(firstId, detail.GetProperty("jumpServerId").GetInt32());
        Assert.Equal("jump-a-" + suffix,
            detail.GetProperty("jumpServerName").GetString());
        Assert.Equal("10.0.0.1",
            detail.GetProperty("jumpServerIpAddress").GetString());

        var self = await SendAsync(admin, HttpMethod.Put, $"/api/servers/{firstId}", new
        {
            providerEnvironmentId = seeded.ProviderEnvironmentId,
            name = "jump-a-" + suffix,
            ipAddress = "10.0.0.1",
            hostname = "jump-a-" + suffix,
            sshPort = 22,
            jumpServerId = firstId
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, self.StatusCode);

        var cycle = await SendAsync(admin, HttpMethod.Put, $"/api/servers/{firstId}", new
        {
            providerEnvironmentId = seeded.ProviderEnvironmentId,
            name = "jump-a-" + suffix,
            ipAddress = "10.0.0.1",
            hostname = "jump-a-" + suffix,
            sshPort = 22,
            jumpServerId = secondId
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, cycle.StatusCode);

        var blocked = await SendAsync(admin, HttpMethod.Delete, $"/api/servers/{firstId}");
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
    }

    [Fact]
    public async Task Jump_host_requires_admin_on_both_environments()
    {
        using var system = await ClientForAsync("jump.cross.system", systemAdmin: true);
        using var admin = await ClientForAsync("jump.cross.admin");
        using var unchangedUser = await ClientForAsync("jump.cross.unchanged");
        using var mover = await ClientForAsync("jump.cross.move");
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var first = await SeedEnvironmentAsync("jump-a-" + suffix);
        var second = await SeedEnvironmentAsync("jump-b-" + suffix);
        var third = await SeedEnvironmentAsync("jump-c-" + suffix);
        var sameEnvJump = await AddServerAsync(first.ProviderEnvironmentId, "jump-same-" + suffix);
        await AssignEnvironmentRoleAsync(
            system, first.ProviderEnvironmentId, "jump.cross.admin", "ServerAdmin", admin);

        object Body(int environmentId, string name, string ip, int? jumpServerId) => new
        {
            providerEnvironmentId = environmentId,
            name,
            ipAddress = ip,
            hostname = name + ".local",
            sshPort = 22,
            jumpServerId
        };

        // Same environment: one ServerAdmin is enough.
        var created = await SendAsync(admin, HttpMethod.Post, "/api/servers",
            Body(first.ProviderEnvironmentId, "jump-target-" + suffix, "10.30.0.1", sameEnvJump));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var targetId = (await ReadAsync(created)).GetProperty("id").GetInt32();

        // Jump host in another environment: denied until its admin role is added.
        var crossUpdate = await SendAsync(admin, HttpMethod.Put, $"/api/servers/{targetId}",
            Body(first.ProviderEnvironmentId, "jump-target-" + suffix, "10.30.0.1", second.ServerId));
        Assert.Equal(HttpStatusCode.Forbidden, crossUpdate.StatusCode);

        var systemCreate = await SendAsync(system, HttpMethod.Post, "/api/servers",
            Body(first.ProviderEnvironmentId, "jump-system-" + suffix, "10.30.0.2", second.ServerId));
        Assert.Equal(HttpStatusCode.Forbidden, systemCreate.StatusCode);

        await AssignEnvironmentRoleAsync(
            system, second.ProviderEnvironmentId, "jump.cross.admin", "ServerAdmin", admin);

        var allowed = await SendAsync(admin, HttpMethod.Put, $"/api/servers/{targetId}",
            Body(first.ProviderEnvironmentId, "jump-target-" + suffix, "10.30.0.1", second.ServerId));
        Assert.Equal(HttpStatusCode.NoContent, allowed.StatusCode);

        // Keeping the same jump host does not add a new environment requirement.
        await AssignEnvironmentRoleAsync(
            system, first.ProviderEnvironmentId, "jump.cross.unchanged", "ServerAdmin",
            unchangedUser);
        var unchanged = await SendAsync(unchangedUser, HttpMethod.Put, $"/api/servers/{targetId}",
            Body(first.ProviderEnvironmentId, "jump-target-" + suffix, "10.30.0.1", second.ServerId));
        Assert.Equal(HttpStatusCode.NoContent, unchanged.StatusCode);

        // Moving the server makes the unchanged jump chain cross A -> C: B is required too.
        await AssignEnvironmentRoleAsync(
            system, first.ProviderEnvironmentId, "jump.cross.move", "ServerAdmin", mover);
        await AssignEnvironmentRoleAsync(
            system, third.ProviderEnvironmentId, "jump.cross.move", "ServerAdmin", mover);
        var deniedMove = await SendAsync(mover, HttpMethod.Put,
            $"/api/servers/{targetId}/provider-environment/{third.ProviderEnvironmentId}");
        Assert.Equal(HttpStatusCode.Forbidden, deniedMove.StatusCode);

        await AssignEnvironmentRoleAsync(
            system, second.ProviderEnvironmentId, "jump.cross.move", "ServerAdmin", mover);
        var allowedMove = await SendAsync(mover, HttpMethod.Put,
            $"/api/servers/{targetId}/provider-environment/{third.ProviderEnvironmentId}");
        Assert.Equal(HttpStatusCode.NoContent, allowedMove.StatusCode);

        var moved = await ReadAsync(await system.GetAsync($"/api/servers/{targetId}"));
        Assert.Equal(third.ProviderEnvironmentId, moved.GetProperty("providerEnvironmentId").GetInt32());
        Assert.Equal(second.ServerId, moved.GetProperty("jumpServerId").GetInt32());
    }

    [Fact]
    public async Task File_transfer_configuration_and_listing_respect_roles()
    {
        using var system = await ClientForAsync("files.system", systemAdmin: true);
        using var admin = await ClientForAsync("files.admin");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(
            system, seeded.ProviderEnvironmentId, "files.admin", "ServerAdmin", admin);

        var denied = await SendAsync(
            admin,
            HttpMethod.Put,
            $"/api/servers/{seeded.ServerId}/file-transfer",
            new { protocol = "Sftp", port = 22 });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var invalid = await SendAsync(
            system,
            HttpMethod.Put,
            $"/api/servers/{seeded.ServerId}/file-transfer",
            new { protocol = "Smtp", port = 21 });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);

        var ftps = await SendAsync(
            system,
            HttpMethod.Put,
            $"/api/servers/{seeded.ServerId}/file-transfer",
            new { protocol = "Ftps" });
        Assert.Equal(HttpStatusCode.NoContent, ftps.StatusCode);

        var ftpsServer = await system.GetFromJsonAsync<JsonElement>(
            $"/api/servers/{seeded.ServerId}");
        Assert.Equal("Ftps", ftpsServer.GetProperty("fileTransferProtocol").GetString());
        Assert.Equal(21, ftpsServer.GetProperty("fileTransferPort").GetInt32());

        var saved = await SendAsync(
            system,
            HttpMethod.Put,
            $"/api/servers/{seeded.ServerId}/file-transfer",
            new { protocol = "Sftp", port = 2222 });
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);

        var server = await system.GetFromJsonAsync<JsonElement>(
            $"/api/servers/{seeded.ServerId}");
        Assert.Equal("Sftp", server.GetProperty("fileTransferProtocol").GetString());
        Assert.Equal(2222, server.GetProperty("fileTransferPort").GetInt32());

        var noRole = await system.GetAsync(
            $"/api/servers/{seeded.ServerId}/files?path=/");
        Assert.Equal(HttpStatusCode.Forbidden, noRole.StatusCode);

        var listing = await ReadAsync(await admin.GetAsync(
            $"/api/servers/{seeded.ServerId}/files?path=/"));
        Assert.Equal("/", listing.GetProperty("path").GetString());
        Assert.Equal(
            "readme.txt",
            listing.GetProperty("items")[0].GetProperty("name").GetString());

        // Senza path la sessione parte dalla home (per SFTP quella dell'utente
        // collegato); un path esplicito resta invariato.
        var home = await ReadAsync(await admin.GetAsync(
            $"/api/servers/{seeded.ServerId}/files"));
        Assert.Equal("/home/tester", home.GetProperty("path").GetString());
        Assert.Equal(
            "readme.txt",
            home.GetProperty("items")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Console_session_resumes_after_socket_close()
    {
        using var admin = await ClientForAsync("console.resume", systemAdmin: true);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(admin, seeded.ProviderEnvironmentId,
            "console.resume", "ServerAdmin", admin);

        var cookie = admin.DefaultRequestHeaders.GetValues("Cookie").Single();

        var first = await ConnectConsoleAsync(cookie, seeded.ServerId, null);
        var sessionId = await ReadSessionIdAsync(first);

        _ssh.Shells.Single().Emit("output-prima-del-refresh");
        Assert.Contains("output-prima-del-refresh", await ReadBinaryAsync(first));

        first.Abort();
        await Task.Delay(300);

        var second = await ConnectConsoleAsync(cookie, seeded.ServerId, sessionId);
        Assert.Equal(sessionId, await ReadSessionIdAsync(second));
        Assert.Contains("output-prima-del-refresh", await ReadBinaryAsync(second));

        await second.SendAsync(
            Encoding.UTF8.GetBytes("{\"type\":\"terminate\"}"),
            WebSocketMessageType.Text, true, CancellationToken.None);
        await Task.Delay(300);

        var third = await ConnectConsoleAsync(cookie, seeded.ServerId, sessionId);
        Assert.NotEqual(sessionId, await ReadSessionIdAsync(third));
        third.Abort();
    }

    [Fact]
    public async Task Console_with_tmux_hit_closes_the_shell_after_socket_close()
    {
        using var admin = await ClientForAsync("console.hit", systemAdmin: true);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(admin, seeded.ProviderEnvironmentId,
            "console.hit", "ServerAdmin", admin);
        var cookie = admin.DefaultRequestHeaders.GetValues("Cookie").Single();

        var first = await ConnectConsoleAsync(cookie, seeded.ServerId, null);
        var sessionId = await ReadSessionIdAsync(first);
        var shell = _ssh.Shells.Single();
        var token = MarkerToken(await shell.ReadInputAsync());
        shell.Emit($"\u001b]1337;InfraOrgITTmux={token}=hit\u0007");
        await Task.Delay(300);

        first.Abort();
        await Task.Delay(500);

        var second = await ConnectConsoleAsync(cookie, seeded.ServerId, sessionId);
        Assert.NotEqual(sessionId, await ReadSessionIdAsync(second));
        Assert.Equal(2, _ssh.Shells.Count);
        second.Abort();
    }

    [Fact]
    public async Task Console_with_tmux_miss_resumes_after_socket_close()
    {
        using var admin = await ClientForAsync("console.miss", systemAdmin: true);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(admin, seeded.ProviderEnvironmentId,
            "console.miss", "ServerAdmin", admin);
        var cookie = admin.DefaultRequestHeaders.GetValues("Cookie").Single();

        var first = await ConnectConsoleAsync(cookie, seeded.ServerId, null);
        var sessionId = await ReadSessionIdAsync(first);
        var shell = _ssh.Shells.Single();
        var token = MarkerToken(await shell.ReadInputAsync());
        shell.Emit($"\u001b]1337;InfraOrgITTmux={token}=miss\u0007");
        await Task.Delay(300);

        first.Abort();
        await Task.Delay(500);

        var second = await ConnectConsoleAsync(cookie, seeded.ServerId, sessionId);
        Assert.Equal(sessionId, await ReadSessionIdAsync(second));
        second.Abort();
    }

    [Fact]
    public async Task Console_with_tmux_hit_then_miss_resumes_last_marker_wins()
    {
        using var admin = await ClientForAsync("console.hitmiss", systemAdmin: true);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(admin, seeded.ProviderEnvironmentId,
            "console.hitmiss", "ServerAdmin", admin);
        var cookie = admin.DefaultRequestHeaders.GetValues("Cookie").Single();

        var first = await ConnectConsoleAsync(cookie, seeded.ServerId, null);
        var sessionId = await ReadSessionIdAsync(first);
        var shell = _ssh.Shells.Single();
        var token = MarkerToken(await shell.ReadInputAsync());
        shell.Emit($"\u001b]1337;InfraOrgITTmux={token}=hit\u0007");
        await Task.Delay(200);
        shell.Emit($"\u001b]1337;InfraOrgITTmux={token}=miss\u0007");
        await Task.Delay(300);

        first.Abort();
        await Task.Delay(500);

        var second = await ConnectConsoleAsync(cookie, seeded.ServerId, sessionId);
        Assert.Equal(sessionId, await ReadSessionIdAsync(second));
        second.Abort();
    }

    [Fact]
    public async Task Console_with_literal_escape_text_stays_unknown_and_resumes()
    {
        using var admin = await ClientForAsync("console.literal", systemAdmin: true);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);
        await AssignEnvironmentRoleAsync(admin, seeded.ProviderEnvironmentId,
            "console.literal", "ServerAdmin", admin);
        var cookie = admin.DefaultRequestHeaders.GetValues("Cookie").Single();

        var first = await ConnectConsoleAsync(cookie, seeded.ServerId, null);
        var sessionId = await ReadSessionIdAsync(first);
        var shell = _ssh.Shells.Single();
        var token = MarkerToken(await shell.ReadInputAsync());
        shell.Emit($@"\033]1337;InfraOrgITTmux={token}=hit\007");
        await Task.Delay(300);

        first.Abort();
        await Task.Delay(500);

        var second = await ConnectConsoleAsync(cookie, seeded.ServerId, sessionId);
        Assert.Equal(sessionId, await ReadSessionIdAsync(second));
        second.Abort();
    }

    [Fact]
    public async Task Console_rejects_non_websocket_and_foreign_origin()
    {
        using var admin = await ClientForAsync("console.admin", systemAdmin: true);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);

        var plain = await admin.GetAsync($"/api/socket/servers/{seeded.ServerId}/console");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, plain.StatusCode);

        var cookie = admin.DefaultRequestHeaders.GetValues("Cookie").Single();
        var client = _factory.Server.CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            request.Headers["Cookie"] = cookie;
            request.Headers["Origin"] = "http://evil.invalid";
        };

        await Assert.ThrowsAnyAsync<Exception>(() => client.ConnectAsync(
            new Uri($"ws://localhost/api/socket/servers/{seeded.ServerId}/console"),
            CancellationToken.None));
    }

    [Fact]
    public async Task Admin_identity_and_menu_crud_with_guards()
    {
        using var admin = await ClientForAsync("admin.identity", systemAdmin: true);
        using var viewer = await ClientForAsync("admin.viewer");
        var suffix = Guid.NewGuid().ToString("N")[..8];

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/users")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/servers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(viewer, HttpMethod.Post, "/api/groups", new { name = "No " + suffix })).StatusCode);

        var group = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/groups",
            new { name = "Gruppo " + suffix }));
        var groupId = group.GetProperty("id").GetInt32();

        var role = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/roles",
            new { name = "Custom " + suffix, label = "Custom", scopeEnum = "System" }));
        var roleId = role.GetProperty("id").GetInt32();

        var user = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/users", new
        {
            username = "admin.user." + suffix,
            name = "Admin",
            surname = "Test",
            groupIds = new[] { groupId },
            roleIds = new[] { roleId }
        }));
        var userId = user.GetProperty("id").GetInt32();
        Assert.Equal(1, user.GetProperty("groups").GetArrayLength());
        Assert.Equal(1, user.GetProperty("roles").GetArrayLength());

        var updated = await SendAsync(admin, HttpMethod.Put, $"/api/users/{userId}", new
        {
            username = "admin.user." + suffix,
            name = "Admin",
            surname = "Test",
            groupIds = new[] { groupId },
            roleIds = Array.Empty<int>()
        });
        Assert.Equal(HttpStatusCode.NoContent, updated.StatusCode);
        var reloaded = await ReadAsync(await admin.GetAsync($"/api/users/{userId}"));
        Assert.Equal(0, reloaded.GetProperty("roles").GetArrayLength());

        var builtInUpdate = await SendAsync(admin, HttpMethod.Put, "/api/roles/3", new
        {
            name = "Renamed",
            label = "Renamed",
            scopeEnum = "System"
        });
        Assert.Equal(HttpStatusCode.Conflict, builtInUpdate.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await SendAsync(admin, HttpMethod.Delete, "/api/roles/3")).StatusCode);

        var parent = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/menus", new
        {
            name = "Menu " + suffix,
            path = "/menu-" + suffix,
            isActive = true,
            hideBackButton = false,
            isVisible = true,
            order = 1,
            parentId = (int?)null,
            roleIds = new[] { 3 }
        }));
        var parentId = parent.GetProperty("id").GetInt32();
        var child = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/menus", new
        {
            name = "Figlio " + suffix,
            path = "/menu-" + suffix + "/figlio",
            isActive = true,
            hideBackButton = false,
            isVisible = true,
            order = 1,
            parentId,
            roleIds = new[] { 3 }
        }));
        var childId = child.GetProperty("id").GetInt32();

        Assert.Equal(HttpStatusCode.Conflict,
            (await SendAsync(admin, HttpMethod.Delete, $"/api/menus/{parentId}")).StatusCode);
        var allMenus = await ReadAsync(await admin.GetAsync("/api/menus/all"));
        Assert.Contains(allMenus.EnumerateArray(), item => item.GetProperty("id").GetInt32() == childId);

        var moved = await SendAsync(admin, HttpMethod.Put, $"/api/menus/{childId}", new
        {
            name = "Figlio aggiornato " + suffix,
            path = "/menu-" + suffix + "/figlio",
            isActive = true,
            hideBackButton = false,
            isVisible = true,
            order = 2,
            parentId,
            roleIds = new[] { 3 }
        });
        Assert.Equal(HttpStatusCode.NoContent, moved.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(admin, HttpMethod.Delete, $"/api/menus/{childId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(admin, HttpMethod.Delete, $"/api/menus/{parentId}")).StatusCode);

        var seeded = await SeedEnvironmentAsync(suffix);
        int operatorRoleId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            operatorRoleId = (await db.Roles.SingleAsync(x => x.Name == "ServerOperator")).Id;
        }
        var assignment = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
            "/api/provider-environment-group-roles", new
            {
                providerEnvironmentId = seeded.ProviderEnvironmentId,
                groupId,
                roleId = operatorRoleId
            }));
        var assignmentId = assignment.GetProperty("id").GetInt32();
        var assignments = await ReadAsync(await admin.GetAsync(
            $"/api/provider-environment-group-roles?providerEnvironmentId={seeded.ProviderEnvironmentId}"));
        Assert.Equal(1, assignments.GetProperty("total").GetInt32());

        int viewerId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            viewerId = (await db.Users.SingleAsync(x => x.Username == "admin.viewer")).Id;
        }
        var viewerUser = await ReadAsync(await admin.GetAsync($"/api/users/{viewerId}"));
        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(admin, HttpMethod.Put, $"/api/users/{viewerId}", new
            {
                username = viewerUser.GetProperty("username").GetString(),
                name = viewerUser.GetProperty("name").GetString(),
                surname = viewerUser.GetProperty("surname").GetString(),
                groupIds = new[] { groupId },
                roleIds = Array.Empty<int>()
            })).StatusCode);

        var operatorMenu = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/menus", new
        {
            name = "Menu operator " + suffix,
            path = "/menu-operator-" + suffix,
            isActive = true,
            hideBackButton = true,
            isVisible = true,
            order = 2,
            parentId = (int?)null,
            roleIds = new[] { operatorRoleId }
        }));
        // PT-07: changing the user's groups revoked the old session.
        using var viewerAfterUpdate = await ClientForAsync("admin.viewer");
        var viewerMenus = await ReadAsync(await viewerAfterUpdate.GetAsync("/api/menus"));
        Assert.Contains(viewerMenus.EnumerateArray(),
            item => item.GetProperty("name").GetString() == "Menu operator " + suffix);
        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(admin, HttpMethod.Delete,
                $"/api/menus/{operatorMenu.GetProperty("id").GetInt32()}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(admin, HttpMethod.Delete,
                $"/api/provider-environment-group-roles/{assignmentId}")).StatusCode);

        int ownId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            ownId = (await db.Users.SingleAsync(x => x.Username == "admin.identity")).Id;
        }
        Assert.Equal(HttpStatusCode.Conflict,
            (await SendAsync(admin, HttpMethod.Delete, $"/api/users/{ownId}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(admin, HttpMethod.Delete, $"/api/users/{userId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(admin, HttpMethod.Delete, $"/api/roles/{roleId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(admin, HttpMethod.Delete, $"/api/groups/{groupId}")).StatusCode);
    }

    [Fact]
    public async Task Legacy_dry_run_maps_reference_and_catalog_fixture()
    {
        using var admin = await ClientForAsync("dryrun.admin", systemAdmin: true);
        var fixture = LegacyFixture.Load(FixturePath());
        fixture.Validate();
        var mapped = fixture.Map();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        db.EnvironmentDefinitions.AddRange(mapped.Environments);
        db.Providers.AddRange(mapped.Providers);
        await db.SaveChangesAsync();
        db.ProviderEnvironments.AddRange(mapped.ProviderEnvironments);
        db.Applications.AddRange(mapped.Applications);
        await db.SaveChangesAsync();
        db.ApplicationVersions.AddRange(mapped.ApplicationVersions);
        db.Projects.AddRange(mapped.Projects);
        await db.SaveChangesAsync();
        db.ApplicationVersionApis.AddRange(mapped.ApplicationVersionApis);
        await db.SaveChangesAsync();
        db.ApplicationApiQueryParams.AddRange(mapped.ApplicationApiQueryParams);
        db.Set<ApplicationProject>().AddRange(mapped.ApplicationProjects);
        await db.SaveChangesAsync();

        Assert.Equal("Provider Demo A",
            (await db.Providers.SingleAsync(x => x.Id == 9101)).Name);
        Assert.Equal("PROD",
            (await db.EnvironmentDefinitions.SingleAsync(x => x.Id == 9002)).Name);
        Assert.Equal("1.0.0",
            (await db.ApplicationVersions.SingleAsync(x => x.Id == 9401)).VersionNumber);
        Assert.Equal("GET",
            (await db.ApplicationVersionApis.SingleAsync(x => x.Id == 9501)).RequestTypeEnum);
        Assert.Equal("DELETE",
            (await db.ApplicationVersionApis.SingleAsync(x => x.Id == 9502)).RequestTypeEnum);
        Assert.Equal("Bool",
            (await db.ApplicationApiQueryParams.SingleAsync(x => x.Id == 9601)).ParamType);

        var providers = await ReadAsync(await admin.GetAsync("/api/providers?q=Provider Demo"));
        Assert.Equal(2, providers.GetProperty("total").GetInt32());

        var environments = await ReadAsync(
            await admin.GetAsync("/api/provider-environments?q=Provider Demo&pageSize=200"));
        Assert.Equal(2, environments.GetProperty("total").GetInt32());
        Assert.Contains(environments.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("label").GetString() == "Provider Demo A / PRE");

        var apis = (await ReadAsync(await admin.GetAsync("/api/application-versions/9401/apis")))
            .GetProperty("items");
        Assert.Equal(1, apis.GetArrayLength());
        Assert.Equal(1, apis[0].GetProperty("queryParamCount").GetInt32());

        var versions = (await ReadAsync(await admin.GetAsync("/api/applications/9301/versions")))
            .GetProperty("items");
        Assert.Equal(2, versions.GetArrayLength());

        var linked = await ReadAsync(await admin.GetAsync("/api/projects/9701/applications"));
        Assert.Equal(1, linked.GetArrayLength());

        var blocked = await SendAsync(admin, HttpMethod.Delete, "/api/providers/9101");
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
    }

    [Fact]
    public async Task Topology_graph_and_diagram_round_trip()
    {
        using var admin = await ClientForAsync("topo.admin", systemAdmin: true);
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var seeded = await SeedEnvironmentAsync(suffix);
        var secondServerId = await AddServerAsync(seeded.ProviderEnvironmentId, "second-" + suffix);
        var catalog = await SeedCatalogAsync(secondServerId, suffix);
        var connectionId = await SeedProxyAsync(seeded.ServerId, secondServerId, catalog.DeployId);

        var topology = await ReadAsync(await admin.GetAsync($"/api/topology?providerId={seeded.ProviderId}"));
        var providers = topology.GetProperty("providers");
        Assert.Equal(1, providers.GetArrayLength());
        var servers = providers[0].GetProperty("environments")[0].GetProperty("servers");
        Assert.Equal(2, servers.GetArrayLength());
        Assert.Contains(servers.EnumerateArray().SelectMany(s => s.GetProperty("applications").EnumerateArray()),
            a => a.GetProperty("type").GetString() == "Backend");
        var connections = topology.GetProperty("proxyConnections");
        Assert.Equal(1, connections.GetArrayLength());
        Assert.Equal("/api", connections[0].GetProperty("routes")[0].GetProperty("route").GetString());

        var diagram = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/diagrams", new
        {
            name = "Diagramma " + suffix,
            description = "Test",
            isDefault = true
        }));
        var diagramId = diagram.GetProperty("id").GetInt32();

        var nodes = await SendAsync(admin, HttpMethod.Put, $"/api/diagrams/{diagramId}/nodes", new object[]
        {
            new { nodeType = "Server", entityId = seeded.ServerId, x = 10, y = 20, collapsed = false },
            new
            {
                nodeType = "ServerApplication",
                entityId = catalog.DeployId,
                x = 300,
                y = 40,
                width = 180,
                height = 60,
                collapsed = false
            }
        });
        Assert.Equal(HttpStatusCode.NoContent, nodes.StatusCode);

        var edges = await SendAsync(admin, HttpMethod.Put, $"/api/diagrams/{diagramId}/edges", new object[]
        {
            new
            {
                proxyConnectionId = connectionId,
                targetNodeType = "ServerApplication",
                targetEntityId = catalog.DeployId,
                sourceHandle = "s-left",
                targetHandle = "t-top",
                bendX = 10,
                bendY = -5
            }
        });
        Assert.Equal(HttpStatusCode.NoContent, edges.StatusCode);

        var graph = await ReadAsync(await admin.GetAsync($"/api/diagrams/{diagramId}/graph"));
        Assert.True(graph.GetProperty("canWrite").GetBoolean());
        Assert.Equal(2, graph.GetProperty("nodes").GetArrayLength());
        var savedEdge = graph.GetProperty("edges")[0];
        Assert.Equal(connectionId, savedEdge.GetProperty("proxyConnectionId").GetInt32());
        Assert.Equal("s-left", savedEdge.GetProperty("sourceHandle").GetString());
        Assert.Equal(10, savedEdge.GetProperty("bendX").GetDouble());

        var secondDiagram = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/diagrams", new
        {
            name = "Diagramma default " + suffix,
            isDefault = true
        }));
        var defaultDiagram = await ReadAsync(await admin.GetAsync("/api/diagrams/default"));
        Assert.Equal(secondDiagram.GetProperty("id").GetInt32(), defaultDiagram.GetProperty("id").GetInt32());
        var first = await ReadAsync(await admin.GetAsync($"/api/diagrams/{diagramId}"));
        Assert.False(first.GetProperty("isDefault").GetBoolean());

        var deleted = await SendAsync(admin, HttpMethod.Delete, $"/api/diagrams/{diagramId}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
    }

    [Fact]
    public async Task Topology_delete_requires_environment_admin()
    {
        using var admin = await ClientForAsync("topo.delete.admin", systemAdmin: true);
        using var envAdmin = await ClientForAsync("topo.delete.env");
        using var viewer = await ClientForAsync("topo.delete.viewer");
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var seeded = await SeedEnvironmentAsync(suffix);

        var preview = await ReadAsync(await viewer.GetAsync(
            $"/api/topology/nodes/Server/{seeded.ServerId}/delete-preview"));
        Assert.Contains(preview.GetProperty("servers").EnumerateArray(),
            item => item.GetString() == "Topo Server " + suffix);

        var denied = await SendAsync(admin, HttpMethod.Delete,
            $"/api/topology/nodes/Server/{seeded.ServerId}");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        await AssignEnvironmentRoleAsync(admin, seeded.ProviderEnvironmentId,
            "topo.delete.env", "ServerAdmin", envAdmin);

        var deleted = await SendAsync(envAdmin, HttpMethod.Delete,
            $"/api/topology/nodes/Server/{seeded.ServerId}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        Assert.False(await db.Servers.AnyAsync(x => x.Id == seeded.ServerId));
        Assert.True(await db.Providers.AnyAsync(x => x.Id == seeded.ProviderId));
        Assert.True(await db.EnvironmentDefinitions.AnyAsync(x => x.Id == seeded.EnvironmentId));
    }

    [Fact]
    public async Task Environment_scoped_diagram_requires_environment_admin()
    {
        using var admin = await ClientForAsync("diagram.admin", systemAdmin: true);
        using var envAdmin = await ClientForAsync("diagram.env");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync(suffix);

        var deniedSystem = await SendAsync(admin, HttpMethod.Post, "/api/diagrams", new
        {
            name = "Diagramma env " + suffix,
            scopeItems = new[] { new { scopeType = "ProviderEnvironment", entityId = seeded.EnvironmentId } }
        });
        Assert.Equal(HttpStatusCode.Forbidden, deniedSystem.StatusCode);

        await AssignEnvironmentRoleAsync(admin, seeded.ProviderEnvironmentId,
            "diagram.env", "ServerAdmin", envAdmin);

        var created = await SendAsync(envAdmin, HttpMethod.Post, "/api/diagrams", new
        {
            name = "Diagramma env " + suffix,
            scopeItems = new[] { new { scopeType = "ProviderEnvironment", entityId = seeded.EnvironmentId } }
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var diagramId = (await ReadAsync(created)).GetProperty("id").GetInt32();

        var nodes = await SendAsync(envAdmin, HttpMethod.Put, $"/api/diagrams/{diagramId}/nodes", new object[]
        {
            new { nodeType = "Server", entityId = seeded.ServerId, x = 1, y = 2, collapsed = false }
        });
        Assert.Equal(HttpStatusCode.NoContent, nodes.StatusCode);

        var envGraph = await ReadAsync(await envAdmin.GetAsync($"/api/diagrams/{diagramId}/graph"));
        Assert.True(envGraph.GetProperty("canWrite").GetBoolean());
        var systemGraph = await ReadAsync(await admin.GetAsync($"/api/diagrams/{diagramId}/graph"));
        Assert.False(systemGraph.GetProperty("canWrite").GetBoolean());

        var deniedProvider = await SendAsync(envAdmin, HttpMethod.Post, "/api/diagrams", new
        {
            name = "Diagramma provider " + suffix,
            scopeItems = new[] { new { scopeType = "Provider", entityId = seeded.ProviderId } }
        });
        Assert.Equal(HttpStatusCode.Forbidden, deniedProvider.StatusCode);

        var deleted = await SendAsync(envAdmin, HttpMethod.Delete, $"/api/diagrams/{diagramId}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
    }

    [Fact]
    public async Task Proxy_crud_requires_admin_on_both_environments()
    {
        using var admin = await ClientForAsync("proxy.admin", systemAdmin: true);
        using var envAdmin = await ClientForAsync("proxy.env");
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var first = await SeedEnvironmentAsync("a-" + suffix);
        var second = await SeedEnvironmentAsync("b-" + suffix);

        var systemAttempt = await SendAsync(admin, HttpMethod.Post, "/api/proxy-connections", new
        {
            sourceServerId = first.ServerId,
            targetServerId = second.ServerId,
            direction = "Outgoing"
        });
        Assert.Equal(HttpStatusCode.Forbidden, systemAttempt.StatusCode);

        await AssignEnvironmentRoleAsync(
            admin, first.ProviderEnvironmentId, "proxy.env", "ServerAdmin", envAdmin);
        var partial = await SendAsync(envAdmin, HttpMethod.Post, "/api/proxy-connections", new
        {
            sourceServerId = first.ServerId,
            targetServerId = second.ServerId,
            direction = "Outgoing"
        });
        Assert.Equal(HttpStatusCode.Forbidden, partial.StatusCode);

        await AssignEnvironmentRoleAsync(
            admin, second.ProviderEnvironmentId, "proxy.env", "ServerAdmin", envAdmin);
        var created = await SendAsync(envAdmin, HttpMethod.Post, "/api/proxy-connections", new
        {
            sourceServerId = first.ServerId,
            targetServerId = second.ServerId,
            direction = "Outgoing"
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var connectionId = (await ReadAsync(created)).GetProperty("id").GetInt32();

        var route = await SendAsync(envAdmin, HttpMethod.Post, $"/api/proxy-connections/{connectionId}/routes",
            new { route = "/api", mappedTo = "/mapped" });
        Assert.Equal(HttpStatusCode.OK, route.StatusCode);

        var duplicate = await SendAsync(envAdmin, HttpMethod.Post, $"/api/proxy-connections/{connectionId}/routes",
            new { route = "/api" });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var shop = await SendAsync(envAdmin, HttpMethod.Post, $"/api/proxy-connections/{connectionId}/routes",
            new { route = "/app", virtualHost = "shop.acme.example", listenPort = 443 });
        Assert.Equal(HttpStatusCode.OK, shop.StatusCode);
        var shopDto = await ReadAsync(shop);
        Assert.Equal("shop.acme.example", shopDto.GetProperty("virtualHost").GetString());
        Assert.Equal(443, shopDto.GetProperty("listenPort").GetInt32());

        var otherHost = await SendAsync(envAdmin, HttpMethod.Post, $"/api/proxy-connections/{connectionId}/routes",
            new { route = "/app", virtualHost = "admin.acme.example", listenPort = 443 });
        Assert.Equal(HttpStatusCode.OK, otherHost.StatusCode);

        var sameHost = await SendAsync(envAdmin, HttpMethod.Post, $"/api/proxy-connections/{connectionId}/routes",
            new { route = "/app", virtualHost = "shop.acme.example", listenPort = 443 });
        Assert.Equal(HttpStatusCode.Conflict, sameHost.StatusCode);

        var otherPort = await SendAsync(envAdmin, HttpMethod.Post, $"/api/proxy-connections/{connectionId}/routes",
            new { route = "/app", virtualHost = "shop.acme.example", listenPort = 8443 });
        Assert.Equal(HttpStatusCode.OK, otherPort.StatusCode);

        var self = await SendAsync(envAdmin, HttpMethod.Post, "/api/proxy-connections", new
        {
            sourceServerId = first.ServerId,
            targetServerId = first.ServerId,
            direction = "Outgoing"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, self.StatusCode);

        var deleted = await SendAsync(envAdmin, HttpMethod.Delete, $"/api/proxy-connections/{connectionId}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
    }


    [Fact]
    public async Task Deployment_proxy_route_requires_admin_on_route_environments()
    {
        using var system = await ClientForAsync("route.system", systemAdmin: true);
        using var deployAdmin = await ClientForAsync("route.deploy");
        var suffix = Guid.NewGuid().ToString("N")[..8];

        var deploymentEnv = await SeedEnvironmentAsync("route-dep-" + suffix);
        var routeEnv = await SeedEnvironmentAsync("route-proxy-" + suffix);
        var secondDeploymentServer = await AddServerAsync(
            deploymentEnv.ProviderEnvironmentId, "route-dep-2-" + suffix);
        var secondRouteServer = await AddServerAsync(
            routeEnv.ProviderEnvironmentId, "route-proxy-2-" + suffix);
        var catalog = await SeedCatalogAsync(deploymentEnv.ServerId, suffix);
        var sameEnvRoute = await SeedRouteAsync(deploymentEnv.ServerId, secondDeploymentServer);
        var crossEnvRoute = await SeedRouteAsync(routeEnv.ServerId, secondRouteServer);

        await AssignEnvironmentRoleAsync(
            system, deploymentEnv.ProviderEnvironmentId, "route.deploy", "ServerAdmin",
            deployAdmin);

        // Route in the deployment environment: one ServerAdmin is enough.
        var same = await SendAsync(deployAdmin, HttpMethod.Post, "/api/server-applications", new
        {
            serverId = deploymentEnv.ServerId,
            applicationVersionId = catalog.VersionId,
            exposedPort = 3001,
            proxyRouteId = sameEnvRoute
        });
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);

        // Route owned by another environment: denied on create.
        var cross = await SendAsync(deployAdmin, HttpMethod.Post, "/api/server-applications", new
        {
            serverId = deploymentEnv.ServerId,
            applicationVersionId = catalog.VersionId,
            exposedPort = 3002,
            proxyRouteId = crossEnvRoute
        });
        Assert.Equal(HttpStatusCode.Forbidden, cross.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
            Assert.Equal(2, await db.ServerApplications.CountAsync(
                x => x.ApplicationVersionId == catalog.VersionId));
        }

        var existing = await ReadAsync(await SendAsync(
            deployAdmin, HttpMethod.Post, "/api/server-applications", new
            {
                serverId = deploymentEnv.ServerId,
                applicationVersionId = catalog.VersionId,
                exposedPort = 3003
            }));
        var deploymentId = existing.GetProperty("id").GetInt32();

        // Denied on update as well, and nothing is persisted.
        var crossUpdate = await SendAsync(deployAdmin, HttpMethod.Put,
            $"/api/server-applications/{deploymentId}", new
            {
                serverId = deploymentEnv.ServerId,
                applicationVersionId = catalog.VersionId,
                exposedPort = 3003,
                proxyRouteId = crossEnvRoute
            });
        Assert.Equal(HttpStatusCode.Forbidden, crossUpdate.StatusCode);

        var afterDenied = await ReadAsync(
            await deployAdmin.GetAsync($"/api/server-applications/{deploymentId}"));
        Assert.Equal(JsonValueKind.Null, afterDenied.GetProperty("proxyRouteId").ValueKind);

        // SystemAdmin is not an environment role (D7=B).
        var systemAttempt = await SendAsync(system, HttpMethod.Post, "/api/server-applications", new
        {
            serverId = deploymentEnv.ServerId,
            applicationVersionId = catalog.VersionId,
            exposedPort = 3004,
            proxyRouteId = sameEnvRoute
        });
        Assert.Equal(HttpStatusCode.Forbidden, systemAttempt.StatusCode);

        await AssignEnvironmentRoleAsync(
            system, routeEnv.ProviderEnvironmentId, "route.deploy", "ServerAdmin",
            deployAdmin);
        var allowed = await SendAsync(deployAdmin, HttpMethod.Put,
            $"/api/server-applications/{deploymentId}", new
            {
                serverId = deploymentEnv.ServerId,
                applicationVersionId = catalog.VersionId,
                exposedPort = 3003,
                proxyRouteId = crossEnvRoute
            });
        Assert.Equal(HttpStatusCode.NoContent, allowed.StatusCode);

        var updated = await ReadAsync(
            await deployAdmin.GetAsync($"/api/server-applications/{deploymentId}"));
        Assert.Equal(crossEnvRoute, updated.GetProperty("proxyRouteId").GetInt32());
    }

    [Fact]
    public async Task Server_inventory_details_round_trip_and_validation()
    {
        using var systemAdmin = await ClientForAsync("details.system", systemAdmin: true);
        using var admin = await ClientForAsync("details.admin");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync("details-" + suffix);
        await AssignEnvironmentRoleAsync(
            systemAdmin, seeded.ProviderEnvironmentId, "details.admin", "ServerAdmin",
            admin);
        var body = new Dictionary<string, object?>
        {
            ["providerEnvironmentId"] = seeded.ProviderEnvironmentId,
            ["name"] = "Details Server " + suffix,
            ["ipAddress"] = "10.20.0.9",
            ["hostname"] = "details.local",
            ["sshPort"] = 22,
            ["jumpServerId"] = null,
            ["publicIpAddress"] = "203.0.113.10",
            ["cpuCores"] = 4,
            ["memoryGb"] = 16,
            ["diskGb"] = 200,
            ["operatingSystem"] = "Debian 12",
            ["haNode"] = "A",
            ["managedBy"] = "Acme Hosting"
        };

        var saved = await SendAsync(admin, HttpMethod.Put, $"/api/servers/{seeded.ServerId}", body);
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);

        var dto = await ReadAsync(await admin.GetAsync($"/api/servers/{seeded.ServerId}"));
        Assert.Equal("203.0.113.10", dto.GetProperty("publicIpAddress").GetString());
        Assert.Equal(4, dto.GetProperty("cpuCores").GetInt32());
        Assert.Equal(16, dto.GetProperty("memoryGb").GetInt32());
        Assert.Equal(200, dto.GetProperty("diskGb").GetInt32());
        Assert.Equal("Debian 12", dto.GetProperty("operatingSystem").GetString());
        Assert.Equal("A", dto.GetProperty("haNode").GetString());
        Assert.Equal("Acme Hosting", dto.GetProperty("managedBy").GetString());

        var searched = await ReadAsync(await admin.GetAsync("/api/servers?q=203.0.113.10"));
        Assert.Contains(
            searched.GetProperty("items").EnumerateArray(),
            x => x.GetProperty("id").GetInt32() == seeded.ServerId);

        body["publicIpAddress"] = "1.2.3";
        var shortIp = await SendAsync(admin, HttpMethod.Put, $"/api/servers/{seeded.ServerId}", body);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, shortIp.StatusCode);

        body["publicIpAddress"] = "203.0.113.10";
        body["cpuCores"] = 0;
        var noCores = await SendAsync(admin, HttpMethod.Put, $"/api/servers/{seeded.ServerId}", body);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noCores.StatusCode);

        body["cpuCores"] = 4;
        body["memoryGb"] = -1;
        var negativeMemory = await SendAsync(admin, HttpMethod.Put, $"/api/servers/{seeded.ServerId}", body);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, negativeMemory.StatusCode);
    }

    [Fact]
    public async Task Deployment_details_round_trip_and_validation()
    {
        using var systemAdmin = await ClientForAsync("deploy.system", systemAdmin: true);
        using var admin = await ClientForAsync("deploy.details");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync("deploy-" + suffix);
        await AssignEnvironmentRoleAsync(
            systemAdmin, seeded.ProviderEnvironmentId, "deploy.details", "ServerAdmin",
            admin);
        var catalog = await SeedCatalogAsync(seeded.ServerId, suffix);

        var created = await SendAsync(admin, HttpMethod.Post, $"/api/servers/{seeded.ServerId}/applications", new
        {
            applicationVersionId = catalog.VersionId,
            exposedPort = 3000,
            runtime = "Container",
            containerImage = "registry.acme.internal/acme/crm-api",
            containerName = "crm-api",
            composeDirectory = "/opt/acme/crm-api",
            hostPort = 7001,
            haRole = "Primary"
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var createdDto = await ReadAsync(created);
        var deployId = createdDto.GetProperty("id").GetInt32();
        Assert.Equal("Container", createdDto.GetProperty("runtime").GetString());
        Assert.Equal("crm-api", createdDto.GetProperty("containerName").GetString());
        Assert.Equal("/opt/acme/crm-api", createdDto.GetProperty("composeDirectory").GetString());
        Assert.Equal(7001, createdDto.GetProperty("hostPort").GetInt32());
        Assert.Equal("Primary", createdDto.GetProperty("haRole").GetString());

        // HostPort equal to ExposedPort is stored as null, container data is cleared.
        var replaced = await SendAsync(admin, HttpMethod.Put, $"/api/server-applications/{deployId}", new
        {
            serverId = seeded.ServerId,
            applicationVersionId = catalog.VersionId,
            exposedPort = 7001,
            hostPort = 7001,
            runtime = "Native"
        });
        Assert.Equal(HttpStatusCode.NoContent, replaced.StatusCode);

        var updated = await ReadAsync(await admin.GetAsync($"/api/server-applications/{deployId}"));
        Assert.Equal("Native", updated.GetProperty("runtime").GetString());
        Assert.Equal(JsonValueKind.Null, updated.GetProperty("hostPort").ValueKind);
        Assert.Equal(JsonValueKind.Null, updated.GetProperty("containerImage").ValueKind);

        var nativeWithImage = await SendAsync(admin, HttpMethod.Put, $"/api/server-applications/{deployId}", new
        {
            serverId = seeded.ServerId,
            applicationVersionId = catalog.VersionId,
            exposedPort = 3000,
            runtime = "Native",
            containerImage = "acme/app"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, nativeWithImage.StatusCode);

        var unknownRuntime = await SendAsync(admin, HttpMethod.Put, $"/api/server-applications/{deployId}", new
        {
            serverId = seeded.ServerId,
            applicationVersionId = catalog.VersionId,
            exposedPort = 3000,
            runtime = "Docker"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknownRuntime.StatusCode);

        var unknownHaRole = await SendAsync(admin, HttpMethod.Put, $"/api/server-applications/{deployId}", new
        {
            serverId = seeded.ServerId,
            applicationVersionId = catalog.VersionId,
            exposedPort = 3000,
            haRole = "Master"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknownHaRole.StatusCode);

        var badHostPort = await SendAsync(admin, HttpMethod.Put, $"/api/server-applications/{deployId}", new
        {
            serverId = seeded.ServerId,
            applicationVersionId = catalog.VersionId,
            exposedPort = 3000,
            hostPort = 70000
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badHostPort.StatusCode);
    }

    [Fact]
    public async Task Application_types_include_database_products()
    {
        using var admin = await ClientForAsync("types.admin", systemAdmin: true);
        var suffix = Guid.NewGuid().ToString("N")[..8];

        foreach (var (type, expected) in new[]
                 {
                     ("MongoDb", "MongoDb"), ("mysql", "MySql"), ("Redis", "Redis"), ("haproxy", "HAProxy"),
                     ("postgresql", "PostgreSql"), ("sqlserver", "SqlServer"), ("oracle", "Oracle")
                 })
        {
            var created = await SendAsync(admin, HttpMethod.Post, "/api/applications", new
            {
                name = $"Type {type} {suffix}",
                description = "",
                basePath = "/types",
                listeningOnPort = 8080,
                type
            });
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            var dto = await ReadAsync(created);
            Assert.Equal(expected, dto.GetProperty("type").GetString());
        }

        var invalid = await SendAsync(admin, HttpMethod.Post, "/api/applications", new
        {
            name = "Type Dbase " + suffix,
            description = "",
            basePath = "/types",
            listeningOnPort = 8080,
            type = "Dbase"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
    }

    [Fact]
    public void Legacy_fixture_rejects_orphan_foreign_keys()
    {
        var fixture = LegacyFixture.Load(FixturePath());
        var broken = fixture with
        {
            ProviderEnvironments = [new LegacyProviderEnvironment(9999, 424242, 9001)]
        };

        var error = Assert.Throws<InvalidOperationException>(broken.Validate);
        Assert.Contains("senza provider", error.Message);
    }

    [Fact]
    public async Task Server_application_dependencies_crud_and_validation()
    {
        using var admin = await ClientForAsync("dep.system", systemAdmin: true);
        using var envAdmin = await ClientForAsync("dep.env");
        using var viewer = await ClientForAsync("dep.viewer");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync("dep-" + suffix);
        var catalog = await SeedCatalogAsync(seeded.ServerId, "dep-" + suffix);
        await AssignEnvironmentRoleAsync(admin, seeded.ProviderEnvironmentId,
            "dep.env", "ServerAdmin", envAdmin);
        const string url = "/api/server-application-dependencies";
        var body = new
        {
            sourceServerApplicationId = catalog.DeployId,
            url = " https://app.example.test/api ",
            description = "Catalog API"
        };

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(viewer, HttpMethod.Post, url, body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(admin, HttpMethod.Post, url, body)).StatusCode);

        var created = await ReadAsync(await SendAsync(envAdmin, HttpMethod.Post, url, body));
        var id = created.GetProperty("id").GetInt32();
        Assert.Equal(catalog.DeployId, created.GetProperty("sourceServerApplicationId").GetInt32());
        Assert.Equal("https://app.example.test/api", created.GetProperty("url").GetString());
        Assert.Equal("Catalog API", created.GetProperty("description").GetString());

        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(envAdmin, HttpMethod.Post, url, body)).StatusCode);

        foreach (var invalid in new[]
                 {
                     "ftp://app.example.test/files",
                     "https://user:secret@app.example.test/api",
                     "https://app.example.test/api?debug=1",
                     "https://app.example.test/api#top",
                     "/relative/path",
                     "",
                     "https://app.example.test/" + new string('a', 500)
                 })
        {
            var rejected = await SendAsync(envAdmin, HttpMethod.Post, url,
                new { sourceServerApplicationId = catalog.DeployId, url = invalid });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        }
        var longDescription = await SendAsync(envAdmin, HttpMethod.Post, url, new
        {
            sourceServerApplicationId = catalog.DeployId,
            url = "https://other.example.test/",
            description = new string('d', 201)
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, longDescription.StatusCode);
        var missingSource = await SendAsync(envAdmin, HttpMethod.Post, url,
            new { sourceServerApplicationId = 987654, url = "https://other.example.test/" });
        Assert.Equal(HttpStatusCode.NotFound, missingSource.StatusCode);

        var listed = await ReadAsync(await viewer.GetAsync($"{url}?serverApplicationId={catalog.DeployId}"));
        Assert.Equal(1, listed.GetProperty("total").GetInt32());

        var updated = await SendAsync(envAdmin, HttpMethod.Put, $"{url}/{id}", new
        {
            sourceServerApplicationId = catalog.DeployId,
            url = "http://app.example.test:8080/v2"
        });
        Assert.Equal(HttpStatusCode.NoContent, updated.StatusCode);
        var read = await ReadAsync(await viewer.GetAsync($"{url}/{id}"));
        Assert.Equal("http://app.example.test:8080/v2", read.GetProperty("url").GetString());
        Assert.Equal(JsonValueKind.Null, read.GetProperty("description").ValueKind);

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(viewer, HttpMethod.Delete, $"{url}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(envAdmin, HttpMethod.Delete, $"{url}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"{url}/{id}")).StatusCode);
    }

    [Fact]
    public async Task Topology_resolves_dependencies_through_virtual_hosts()
    {
        using var admin = await ClientForAsync("dep.topology", systemAdmin: true);
        var seeded = await SeedDependencyTopologyAsync();

        var topology = await ReadAsync(await admin.GetAsync($"/api/topology?providerId={seeded.ProviderId}"));

        var virtualHost = Assert.Single(topology.GetProperty("virtualHosts").EnumerateArray(),
            x => x.GetProperty("host").GetString() == "app.example.test");
        Assert.Equal(seeded.ProviderEnvironmentId, virtualHost.GetProperty("environmentId").GetInt32());
        Assert.Equal([seeded.EdgeServerId],
            virtualHost.GetProperty("entryServerIds").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Contains(topology.GetProperty("virtualHosts").EnumerateArray(), x =>
            x.GetProperty("host").GetString() == "partner.example.test" &&
            x.GetProperty("entryServerIds").GetArrayLength() == 0);

        var dependencies = topology.GetProperty("dependencies").EnumerateArray()
            .ToDictionary(x => x.GetProperty("url").GetString()!);
        Assert.Equal(4, dependencies.Count);

        var sys = dependencies["https://app.example.test/sys/api"];
        Assert.Equal(seeded.SysAppId, sys.GetProperty("targetServerApplicationId").GetInt32());
        Assert.Equal([seeded.SysRouteId], RouteIds(sys));
        Assert.Equal(seeded.ProviderEnvironmentId, sys.GetProperty("hostEnvironmentId").GetInt32());

        var chained = dependencies["https://app.example.test/sysx"];
        Assert.Equal(seeded.RootAppId, chained.GetProperty("targetServerApplicationId").GetInt32());
        Assert.Equal([seeded.EdgeRootRouteId, seeded.InternalRouteId], RouteIds(chained));

        var direct = dependencies["http://10.0.0.3:9090/status"];
        Assert.Equal(seeded.SysAppId, direct.GetProperty("targetServerApplicationId").GetInt32());
        Assert.Equal(JsonValueKind.Null, direct.GetProperty("host").ValueKind);

        var external = dependencies["https://partner.example.test/api"];
        Assert.Equal("partner.example.test", external.GetProperty("host").GetString());
        Assert.Equal(seeded.ProviderEnvironmentId, external.GetProperty("hostEnvironmentId").GetInt32());
        Assert.Equal(JsonValueKind.Null, external.GetProperty("targetServerApplicationId").ValueKind);

        static List<int> RouteIds(JsonElement dependency) =>
            dependency.GetProperty("proxyRouteIds").EnumerateArray().Select(x => x.GetInt32()).ToList();
    }

    [Fact]
    public async Task Diagram_saves_virtual_host_nodes_and_drops_virtual_host_edges()
    {
        using var admin = await ClientForAsync("dep.diagram", systemAdmin: true);
        var seeded = await SeedDependencyTopologyAsync();

        var diagram = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/diagrams", new
        {
            name = "Virtual hosts " + Guid.NewGuid().ToString("N")[..8],
            scopeItems = new[] { new { scopeType = "Provider", entityId = seeded.ProviderId } }
        }));
        var diagramId = diagram.GetProperty("id").GetInt32();

        var nodes = await SendAsync(admin, HttpMethod.Put, $"/api/diagrams/{diagramId}/nodes", new object[]
        {
            new { nodeType = "Server", entityId = seeded.EdgeServerId, x = 0, y = 0, collapsed = false },
            new
            {
                nodeType = "VirtualHost", entityId = seeded.ProviderEnvironmentId,
                entityKey = " APP.Example.Test ", x = 120, y = 40, collapsed = false
            },
            new
            {
                nodeType = "VirtualHost", entityId = seeded.ProviderEnvironmentId,
                entityKey = "partner.example.test", x = 240, y = 40, collapsed = false
            },
            new
            {
                nodeType = "VirtualHost", entityId = seeded.ProviderEnvironmentId,
                entityKey = "unknown.example.test", x = 360, y = 40, collapsed = false
            }
        });
        Assert.Equal(HttpStatusCode.NoContent, nodes.StatusCode);

        var moved = await SendAsync(admin, HttpMethod.Put, $"/api/diagrams/{diagramId}/nodes", new object[]
        {
            new
            {
                nodeType = "VirtualHost", entityId = seeded.ProviderEnvironmentId,
                entityKey = "app.example.test", x = 150, y = 45, collapsed = true
            }
        });
        Assert.Equal(HttpStatusCode.NoContent, moved.StatusCode);

        var keyOnServer = await SendAsync(admin, HttpMethod.Put, $"/api/diagrams/{diagramId}/nodes", new object[]
        {
            new { nodeType = "Server", entityId = seeded.EdgeServerId, entityKey = "x", x = 0, y = 0, collapsed = false }
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, keyOnServer.StatusCode);

        var edges = await SendAsync(admin, HttpMethod.Put, $"/api/diagrams/{diagramId}/edges", new object[]
        {
            new
            {
                proxyConnectionId = seeded.EdgeConnectionId,
                targetNodeType = "VirtualHost",
                targetEntityId = seeded.ProviderEnvironmentId
            }
        });
        Assert.Equal(HttpStatusCode.NoContent, edges.StatusCode);

        var graph = await ReadAsync(await admin.GetAsync($"/api/diagrams/{diagramId}/graph"));
        var savedNodes = graph.GetProperty("nodes").EnumerateArray().ToList();
        Assert.Equal(3, savedNodes.Count);
        Assert.Equal("", savedNodes.Single(x => x.GetProperty("nodeType").GetString() == "Server")
            .GetProperty("entityKey").GetString());
        var app = savedNodes.Single(x => x.GetProperty("entityKey").GetString() == "app.example.test");
        Assert.Equal("VirtualHost", app.GetProperty("nodeType").GetString());
        Assert.Equal(150, app.GetProperty("x").GetDouble());
        Assert.True(app.GetProperty("collapsed").GetBoolean());
        Assert.Contains(savedNodes, x => x.GetProperty("entityKey").GetString() == "partner.example.test");
        Assert.Equal(0, graph.GetProperty("edges").GetArrayLength());
    }

    private async Task<DependencyTopology> SeedDependencyTopologyAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var seeded = await SeedEnvironmentAsync("vhost-" + suffix);
        var internalId = await AddServerAsync(seeded.ProviderEnvironmentId, "vhost-internal-" + suffix);
        var appServerId = await AddServerAsync(seeded.ProviderEnvironmentId, "vhost-app-" + suffix);
        var root = await SeedCatalogAsync(appServerId, "vhost-root-" + suffix);
        var caller = await SeedCatalogAsync(internalId, "vhost-caller-" + suffix);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var appServer = await db.Servers.SingleAsync(x => x.Id == appServerId);
        appServer.IpAddress = "10.0.0.3";
        appServer.Hostname = "app-03.example.test";
        var sys = new ServerApplication
        {
            ServerId = appServerId,
            ApplicationVersionId = root.VersionId,
            ExposedPort = 80,
            HostPort = 9090
        };
        db.ServerApplications.Add(sys);
        var edge = new ProxyConnection
        {
            SourceServerId = seeded.ServerId, TargetServerId = internalId, Direction = "Outgoing"
        };
        var inner = new ProxyConnection
        {
            SourceServerId = internalId, TargetServerId = appServerId, Direction = "Outgoing"
        };
        db.ProxyConnections.AddRange(edge, inner);
        await db.SaveChangesAsync();

        var internalRoute = new ProxyRoute
        {
            ProxyConnectionId = inner.Id, Route = "/", VirtualHost = "app.example.test",
            TargetServerApplicationId = root.DeployId
        };
        var edgeRoot = new ProxyRoute
        {
            ProxyConnectionId = edge.Id, Route = "/", VirtualHost = "App.Example.Test",
            TargetProxyConnectionId = inner.Id
        };
        var edgeSys = new ProxyRoute
        {
            ProxyConnectionId = edge.Id, Route = "/sys", VirtualHost = "app.example.test",
            TargetServerApplicationId = sys.Id
        };
        db.ProxyRoutes.AddRange(internalRoute, edgeRoot, edgeSys);
        db.ServerApplicationDependencies.AddRange(
            new[]
            {
                "https://app.example.test/sys/api",
                "https://app.example.test/sysx",
                "http://10.0.0.3:9090/status",
                "https://partner.example.test/api"
            }.Select(url => new ServerApplicationDependency
            {
                SourceServerApplicationId = caller.DeployId,
                Url = url
            }));
        await db.SaveChangesAsync();

        return new DependencyTopology(
            seeded.ProviderId, seeded.ProviderEnvironmentId, seeded.ServerId, edge.Id,
            root.DeployId, sys.Id, edgeRoot.Id, edgeSys.Id, internalRoute.Id);
    }

    private sealed record DependencyTopology(
        int ProviderId,
        int ProviderEnvironmentId,
        int EdgeServerId,
        int EdgeConnectionId,
        int RootAppId,
        int SysAppId,
        int EdgeRootRouteId,
        int SysRouteId,
        int InternalRouteId);

    private async Task<SeededEnvironment> SeedEnvironmentAsync(string suffix)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var provider = new Provider { Name = "Topo Provider " + suffix };
        var environment = new EnvironmentDefinition
        {
            Name = "Topo Env " + suffix,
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
            Name = "Topo Server " + suffix,
            IpAddress = "10.20.0.1",
            Hostname = "topo.local"
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();

        return new SeededEnvironment(provider.Id, environment.Id, providerEnvironment.Id, server.Id);
    }

    private async Task<int> AddServerAsync(int providerEnvironmentId, string suffix)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var server = new Server
        {
            ProviderEnvironmentId = providerEnvironmentId,
            Name = "Topo Server " + suffix,
            IpAddress = "10.20.0.2",
            Hostname = "topo-2.local"
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();
        return server.Id;
    }

    private async Task<SeededCatalog> SeedCatalogAsync(int serverId, string suffix)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var application = new Application
        {
            Name = "Topo App " + suffix,
            Description = "",
            BasePath = "/topo",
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

        var project = new Project { Name = "Topo Project " + suffix, Description = "Test" };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        db.Set<ApplicationProject>().Add(new ApplicationProject
        {
            ApplicationsId = application.Id,
            ProjectsId = project.Id
        });
        await db.SaveChangesAsync();

        return new SeededCatalog(application.Id, version.Id, deploy.Id, project.Id);
    }

    private async Task<int> SeedProxyAsync(int sourceServerId, int targetServerId, int targetApplicationId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var connection = new ProxyConnection
        {
            SourceServerId = sourceServerId,
            TargetServerId = targetServerId,
            Direction = "Outgoing"
        };
        db.ProxyConnections.Add(connection);
        await db.SaveChangesAsync();

        db.ProxyRoutes.Add(new ProxyRoute
        {
            ProxyConnectionId = connection.Id,
            Route = "/api",
            MappedTo = "/mapped",
            TargetServerApplicationId = targetApplicationId
        });
        await db.SaveChangesAsync();
        return connection.Id;
    }

    private async Task<int> SeedRouteAsync(int sourceServerId, int targetServerId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var connection = new ProxyConnection
        {
            SourceServerId = sourceServerId,
            TargetServerId = targetServerId,
            Direction = "Outgoing"
        };
        db.ProxyConnections.Add(connection);
        await db.SaveChangesAsync();

        var route = new ProxyRoute
        {
            ProxyConnectionId = connection.Id,
            Route = "/route-" + Guid.NewGuid().ToString("N")[..8]
        };
        db.ProxyRoutes.Add(route);
        await db.SaveChangesAsync();
        return route.Id;
    }

    private sealed record SeededEnvironment(
        int ProviderId,
        int EnvironmentId,
        int ProviderEnvironmentId,
        int ServerId);

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        public Uri? LastUri { get; private set; }
        public bool Fail { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            if (Fail)
                throw new HttpRequestException("connessione rifiutata");

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
            return Task.FromResult(response);
        }
    }

    private async Task<WebSocket> ConnectConsoleAsync(
        string cookie, int serverId, string? resume)
    {
        var client = _factory.Server.CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            request.Headers["Cookie"] = cookie;
            request.Headers["Origin"] = "http://localhost:3000";
        };
        var query = resume is null ? "" : $"?resume={Uri.EscapeDataString(resume)}";
        return await client.ConnectAsync(
            new Uri($"ws://localhost/api/socket/servers/{serverId}/console{query}"),
            CancellationToken.None);
    }

    private static async Task<string> ReadSessionIdAsync(WebSocket socket)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[4096];
        var result = await socket.ReceiveAsync(buffer, cts.Token);
        Assert.Equal(WebSocketMessageType.Text, result.MessageType);
        using var document = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
        return document.RootElement.GetProperty("id").GetString()!;
    }

    private static string MarkerToken(string bootstrap)
    {
        const string marker = "InfraOrgITTmux=";
        var start = bootstrap.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, "token del marker non trovato nel bootstrap");
        var rest = bootstrap[(start + marker.Length)..];
        var end = rest.IndexOf('=');
        return rest[..end];
    }

    private static async Task<string> ReadBinaryAsync(WebSocket socket)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[64 * 1024];
        var received = new List<byte>();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cts.Token);
            if (result.MessageType == WebSocketMessageType.Close)
                break;
            received.AddRange(buffer.AsSpan(0, result.Count).ToArray());
            if (result.EndOfMessage)
                break;
        }

        return Encoding.UTF8.GetString(received.ToArray());
    }

    private sealed class FakeFileTransfer : IFileTransferConnector
    {
        public Task<IFileTransferSession> ConnectAsync(
            Server server, CancellationToken ct) =>
            Task.FromResult<IFileTransferSession>(new Session());

        private sealed class Session : IFileTransferSession
        {
            // Home fittizia diversa da "/" per verificare il default.
            public string HomePath => "/home/tester";

            public Task<IReadOnlyList<RemoteFileEntry>> ListAsync(
                string path, CancellationToken ct) =>
                Task.FromResult<IReadOnlyList<RemoteFileEntry>>(
                [
                    new RemoteFileEntry(
                        "readme.txt", "/readme.txt", false, 12, DateTime.UtcNow)
                ]);

            public Task DownloadAsync(
                string path, Stream destination, CancellationToken ct) =>
                Task.CompletedTask;

            public Task UploadAsync(
                string path, Stream source, CancellationToken ct) =>
                Task.CompletedTask;

            public Task CreateDirectoryAsync(string path, CancellationToken ct) =>
                Task.CompletedTask;

            public Task RenameAsync(
                string path, string newPath, bool isDirectory, CancellationToken ct) =>
                Task.CompletedTask;

            public Task DeleteAsync(
                string path, bool isDirectory, CancellationToken ct) =>
                Task.CompletedTask;

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeCatalog : IEndOfLifeCatalog
    {
        public Task<OsCatalogResult?> LookupAsync(
            OsReleaseInfo info, bool ltsOnly, CancellationToken ct) =>
            Task.FromResult<OsCatalogResult?>(new OsCatalogResult(
                "ubuntu",
                "24.04",
                true,
                new DateOnly(2027, 4, 30),
                null));
    }

    private sealed class FakeSsh : ISshConnector
    {
        public SshCommandResult Result { get; set; } = new(0, "");
        public List<string> Scripts { get; } = [];
        public List<FakeShell> Shells { get; } = [];
        public List<Server> Servers { get; } = [];

        public Task<ISshSession> ConnectAsync(Server server, CancellationToken ct)
        {
            Servers.Add(server);
            return Task.FromResult<ISshSession>(new FakeSession(this));
        }

        public Task<InfraOrgIt.Api.Infrastructure.Files.IFileTransferSession> OpenSftpAsync(
            Server server, ServerCredential credential, int port, CancellationToken ct) =>
            throw new NotSupportedException();

        private sealed class FakeSession(FakeSsh owner) : ISshSession
        {
            public Task<SshCommandResult> RunAsync(
                string script, TimeSpan timeout, CancellationToken ct)
            {
                owner.Scripts.Add(script);
                return Task.FromResult(owner.Result);
            }

            public Task<IShellSession> OpenShellAsync(
                uint columns, uint rows, CancellationToken ct)
            {
                var shell = new FakeShell();
                owner.Shells.Add(shell);
                return Task.FromResult<IShellSession>(shell);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeShell : IShellSession
    {
        private readonly Pipe _output = new();
        private readonly Pipe _input = new();

        public FakeShell()
        {
            Stream = new DuplexStream(_output.Reader.AsStream(), _input.Writer.AsStream());
        }

        public Stream Stream { get; }

        public void Emit(string text) =>
            _output.Writer.WriteAsync(Encoding.UTF8.GetBytes(text))
                .AsTask().GetAwaiter().GetResult();

        public async Task<string> ReadInputAsync()
        {
            var buffer = new byte[16 * 1024];
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var read = await _input.Reader.AsStream().ReadAsync(buffer, cts.Token);
            return Encoding.UTF8.GetString(buffer, 0, read);
        }

        public void Resize(uint columns, uint rows)
        {
        }

        public async ValueTask DisposeAsync()
        {
            await _output.Writer.CompleteAsync();
            await _input.Writer.CompleteAsync();
            await _output.Reader.CompleteAsync();
            await _input.Reader.CompleteAsync();
        }
    }

    private sealed class DuplexStream(Stream reader, Stream writer) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => writer.Flush();
        public override Task FlushAsync(CancellationToken ct) => writer.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) =>
            reader.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken ct = default) =>
            reader.ReadAsync(buffer, ct);
        public override void Write(byte[] buffer, int offset, int count) =>
            writer.Write(buffer, offset, count);
        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
            writer.WriteAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed record SeededCatalog(
        int ApplicationId,
        int VersionId,
        int DeployId,
        int ProjectId);

    private static string FixturePath() =>
        Path.Combine(AppContext.BaseDirectory, "Legacy", "Fixtures", "legacy-reference-catalog.json");

    private async Task<int> CreateProviderEnvironmentAsync(HttpClient admin)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var provider = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/providers",
            new { name = "Provider " + suffix }));
        var environment = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/environments",
            new { name = "Ambiente " + suffix, description = "" }));
        var providerEnvironment = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
            "/api/provider-environments", new
            {
                providerId = provider.GetProperty("id").GetInt32(),
                environmentId = environment.GetProperty("id").GetInt32()
            }));
        return providerEnvironment.GetProperty("id").GetInt32();
    }

    private async Task<int> CreateApplicationVersionAsync(HttpClient admin)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var application = await ReadAsync(await SendAsync(admin, HttpMethod.Post, "/api/applications", new
        {
            name = "App " + suffix,
            description = "",
            basePath = "/app",
            listeningOnPort = 8080
        }));
        var version = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
            $"/api/applications/{application.GetProperty("id").GetInt32()}/versions",
            new { versionNumber = "1.0.0" }));
        return version.GetProperty("id").GetInt32();
    }

    private async Task AssignEnvironmentRoleAsync(
        HttpClient admin, int environmentId, string username, string role,
        HttpClient? targetClient = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

        var user = await db.Users.SingleAsync(x => x.Username == username);
        var group = new Group { Name = "Gruppo " + Guid.NewGuid().ToString("N")[..8] };
        db.Groups.Add(group);
        await db.SaveChangesAsync();

        db.GroupUsers.Add(new GroupUser { GroupsId = group.Id, UsersId = user.Id });
        var dbRole = await db.Roles.SingleAsync(x => x.Name == role);
        await db.SaveChangesAsync();

        var response = await SendAsync(admin, HttpMethod.Post,
            $"/api/provider-environments/{environmentId}/group-roles",
            new { groupId = group.Id, roleId = dbRole.Id });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // PT-07: the grant revoked the target user's old session.
        if (targetClient is not null)
            await RefreshSessionAsync(targetClient, username);
    }

    private async Task RefreshSessionAsync(HttpClient client, string username)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var roles = await db.Users.Where(x => x.Username == username)
            .SelectMany(x => x.Roles.Select(role => role.Name))
            .ToListAsync();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionStore>();
        var sessionId = sessions.Create(new SessionData(
            username, "Test", "User", null,
            DateTimeOffset.UtcNow.AddHours(1), null, "csrf", roles));
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Add("Cookie",
            $"{SessionCookie.Session(false)}={sessionId}");
    }

    private async Task<HttpClient> ClientForAsync(string username, bool systemAdmin = false)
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
            var assigned = await db.RoleUsers.AnyAsync(
                x => x.RolesId == role.Id && x.UsersId == user.Id);
            if (!assigned)
            {
                db.RoleUsers.Add(new RoleUser { RolesId = role.Id, UsersId = user.Id });
                await db.SaveChangesAsync();
            }
        }

        var sessions = scope.ServiceProvider.GetRequiredService<ISessionStore>();
        var sessionId = sessions.Create(new SessionData(
            username, "Test", "User", null,
            DateTimeOffset.UtcNow.AddHours(1), null, "csrf",
            systemAdmin ? ["SystemAdmin"] : []));

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("Cookie", $"{SessionCookie.Session(false)}={sessionId}");
        return client;
    }


    private static async Task<HttpResponseMessage> SendWithMatchAsync(
        HttpClient client,
        HttpMethod method,
        string url,
        object body,
        string version)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        request.Headers.TryAddWithoutValidation("If-Match", version);
        request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string url,
        object? body = null,
        string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        if (idempotencyKey is not null)
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
