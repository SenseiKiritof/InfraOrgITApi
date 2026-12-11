using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using InfraOrgIt.Api.BuildingBlocks.Auth;
using InfraOrgIt.Api.Features.Certificates;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// The HAProxy certificate tab delegates to the shared services: upload and
/// replace import through the canonical path and deploy to HaproxyStorage,
/// while delete removes from the instance storage only and leaves the catalogue
/// record untouched. The executor is faked, so no node is contacted.
/// </summary>
public sealed class HaproxyCertificateTabTests : IAsyncLifetime
{
    private static readonly string TestCredentialKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private static readonly string TestKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;
    private RecordingDeploymentExecutor _executor = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("HaproxyCertTab");
        _executor = new RecordingDeploymentExecutor();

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
            builder.UseSetting("Certificates:ProbeEnabled", "false");
            builder.UseSetting("Certificates:CurrentKeyVersion", "1");
            builder.UseSetting("Certificates:KeyRetentionDays", "30");
            builder.UseSetting("Certificates:KeyEncryptionKeys:1", TestKey);
            builder.UseSetting("Haproxy:RefreshEnabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ICertificateDeploymentExecutor>();
                services.AddSingleton<ICertificateDeploymentExecutor>(_executor);
            });
        });
        await Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
    }

    // 1. delete di un certificato referenziato: rifiutato, e il record resta.
    [Fact]
    public async Task Delete_of_a_referenced_certificate_is_refused()
    {
        var seeded = await SeedAsync("refused");
        _executor.ReferencesCertificate = true;
        using var admin = await ClientForAsync("tab.refused",
            seeded.ProviderEnvironmentId);

        using var response = await SendAsync(
            admin, HttpMethod.Delete,
            $"/api/haproxy/instances/{seeded.InstanceId}/certificates/site.pem");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(_executor.Removals);
        await using var db = Db();
        Assert.True(await db.Certificates.AnyAsync(x => x.Id == seeded.CertificateId));
    }

    // 2. delete riuscito: rimuove dallo storage e lascia il record nel catalogo.
    [Fact]
    public async Task Delete_removes_from_the_storage_and_keeps_the_catalogue_record()
    {
        var seeded = await SeedAsync("keeps");
        _executor.ReferencesCertificate = false;
        using var admin = await ClientForAsync("tab.keeps",
            seeded.ProviderEnvironmentId);

        using var response = await SendAsync(
            admin, HttpMethod.Delete,
            $"/api/haproxy/instances/{seeded.InstanceId}/certificates/site.pem");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var removal = Assert.Single(_executor.Removals);
        Assert.Equal(seeded.InstanceId, removal.InstanceId);
        Assert.Equal("site.pem", removal.StorageName);

        await using var db = Db();
        var certificate = await db.Certificates.SingleAsync(
            x => x.Id == seeded.CertificateId);
        Assert.Equal("Imported", certificate.Source);
        Assert.True(await db.CertificateVersions.AnyAsync(
            x => x.CertificateId == seeded.CertificateId));
    }

    // 3. upload senza chiave: 400, niente import, niente deploy.
    [Fact]
    public async Task Upload_without_a_private_key_is_rejected_with_400()
    {
        var seeded = await SeedAsync("nokey");
        using var admin = await ClientForAsync("tab.nokey",
            seeded.ProviderEnvironmentId);
        using var certificate = SelfSigned("nokey.example");

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("nokey"), "name");
        form.Add(new ByteArrayContent(
                System.Text.Encoding.UTF8.GetBytes(certificate.Pem)),
            "file", "nokey.pem");

        using var response = await SendFormAsync(
            admin,
            $"/api/haproxy/instances/{seeded.InstanceId}/certificates", form);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("private_key_required", body);
        Assert.Empty(_executor.Deployments);
        await using var db = Db();
        Assert.False(await db.Certificates.AnyAsync(x =>
            x.Thumbprint == CertificateProbe.ThumbprintOf(certificate.Certificate)));
    }

    // 4. upload con chiave: record, target HaproxyStorage e deploy.
    [Fact]
    public async Task Upload_with_a_key_creates_the_record_the_target_and_the_deploy()
    {
        var seeded = await SeedAsync("withkey");
        using var admin = await ClientForAsync("tab.withkey",
            seeded.ProviderEnvironmentId);
        using var certificate = SelfSigned("withkey.example", withKey: true);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("withkey"), "name");
        form.Add(new ByteArrayContent(
                System.Text.Encoding.UTF8.GetBytes($"{certificate.Pem}\n{certificate.KeyPem}")),
            "file", "withkey.pem");

        using var response = await SendFormAsync(
            admin,
            $"/api/haproxy/instances/{seeded.InstanceId}/certificates", form);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var deployment = Assert.Single(_executor.Deployments);
        Assert.Equal("HaproxyStorage", deployment.Kind);
        Assert.Equal(seeded.InstanceId, deployment.HaproxyInstanceId);
        Assert.Equal("withkey", deployment.StorageName);

        await using var db = Db();
        var stored = await db.Certificates.SingleAsync(
            x => x.Id == deployment.CertificateId);
        Assert.True(stored.HasPrivateKey);
        Assert.Equal("Imported", stored.Source);
        Assert.True(await db.CertificateKeys.AnyAsync(
            x => x.CertificateId == stored.Id));
        var persisted = await db.CertificateDeployments.SingleAsync(
            x => x.Id == deployment.Id);
        Assert.Equal("HaproxyStorage", persisted.Kind);
        Assert.Equal(seeded.InstanceId, persisted.HaproxyInstanceId);
    }

    // 5. upload con chiave su un record adottato senza chiave: HasPrivateKey sale.
    [Fact]
    public async Task Upload_with_a_key_promotes_an_adopted_record_to_has_private_key()
    {
        var suffix = "promote" + Guid.NewGuid().ToString("N")[..6];
        var seeded = await SeedAsync(suffix);
        using var admin = await ClientForAsync("tab.promote",
            seeded.ProviderEnvironmentId);

        // Seed the "adopted without key" state directly: the record carries the
        // same thumbprint the upload will present, with HasPrivateKey false and
        // no CertificateKey row. This is what an adopted certificate looks like.
        using var certificate = SelfSigned($"promote-{suffix}.example", withKey: true);
        var thumbprint = CertificateProbe.ThumbprintOf(certificate.Certificate);
        int certificateId;
        await using (var db = Db())
        {
            var adopted = new Certificate
            {
                Name = "Adopted " + suffix,
                Source = "Discovered",
                Status = "Valid",
                Subject = "",
                Issuer = "",
                SerialNumber = "",
                Thumbprint = thumbprint,
                HasPrivateKey = false
            };
            db.Certificates.Add(adopted);
            await db.SaveChangesAsync();
            db.CertificateVersions.Add(new CertificateVersion
            {
                CertificateId = adopted.Id,
                Pem = certificate.Pem,
                Thumbprint = thumbprint,
                Issuer = "",
                Subject = "",
                Source = "Discovered"
            });
            await db.SaveChangesAsync();
            certificateId = adopted.Id;
        }

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("promote"), "name");
        form.Add(new ByteArrayContent(
                System.Text.Encoding.UTF8.GetBytes($"{certificate.Pem}\n{certificate.KeyPem}")),
            "file", "promote.pem");
        using var response = await SendFormAsync(
            admin,
            $"/api/haproxy/instances/{seeded.InstanceId}/certificates", form);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        await using var check = Db();
        var promoted = await check.Certificates.SingleAsync(x => x.Id == certificateId);
        Assert.True(promoted.HasPrivateKey);
        Assert.True(await check.CertificateKeys.AnyAsync(
            x => x.CertificateId == certificateId));
        Assert.Single(_executor.Deployments);
    }


    // 6. ambito: se il certificato ha target in un ambiente dove l'utente non e'
    //    ServerAdmin, upload e replace devono dare 403 e non creare versioni.
    [Fact]
    public async Task Upload_on_a_certificate_reaching_another_environment_is_forbidden()
    {
        var suffix = "scope" + Guid.NewGuid().ToString("N")[..6];
        var seeded = await SeedAsync(suffix);
        using var admin = await ClientForAsync("tab.scope",
            seeded.ProviderEnvironmentId);
        using var certificate = SelfSigned($"scope-{suffix}.example", withKey: true);
        var thumbprint = CertificateProbe.ThumbprintOf(certificate.Certificate);

        // The same thumbprint already sits in the catalogue with a target in an
        // environment the caller cannot administer.
        int foreignEnvironmentId;
        await using (var db = Db())
        {
            var foreignProvider = new Provider { Name = "Foreign " + suffix };
            var foreignEnvironment = new EnvironmentDefinition
            {
                Name = "Foreign Env " + suffix,
                Description = ""
            };
            db.Providers.Add(foreignProvider);
            db.EnvironmentDefinitions.Add(foreignEnvironment);
            await db.SaveChangesAsync();
            var foreign = new ProviderEnvironment
            {
                ProviderId = foreignProvider.Id,
                EnvironmentDefinitionId = foreignEnvironment.Id
            };
            db.ProviderEnvironments.Add(foreign);
            await db.SaveChangesAsync();
            foreignEnvironmentId = foreign.Id;

            var existing = new Certificate
            {
                Name = "Shared " + suffix,
                Source = "Discovered",
                Status = "Valid",
                Subject = "",
                Issuer = "",
                SerialNumber = "",
                Thumbprint = thumbprint,
                HasPrivateKey = false
            };
            db.Certificates.Add(existing);
            await db.SaveChangesAsync();
            db.CertificateVersions.Add(new CertificateVersion
            {
                CertificateId = existing.Id,
                Pem = certificate.Pem,
                Thumbprint = thumbprint,
                Issuer = "",
                Subject = "",
                Source = "Discovered"
            });
            db.CertificateTargets.Add(new CertificateTarget
            {
                CertificateId = existing.Id,
                Host = $"scope-{suffix}.example",
                Port = 443,
                Source = "ProxyRoute",
                ProviderEnvironmentId = foreignEnvironmentId
            });
            await db.SaveChangesAsync();
        }

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("scope"), "name");
        form.Add(new ByteArrayContent(
                System.Text.Encoding.UTF8.GetBytes(
                    $"{certificate.Pem}\n{certificate.KeyPem}")),
            "file", "scope.pem");
        using var response = await SendFormAsync(
            admin,
            $"/api/haproxy/instances/{seeded.InstanceId}/certificates", form);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_executor.Deployments);
        await using var check = Db();
        var versions = await check.CertificateVersions.CountAsync(x =>
            x.Thumbprint == thumbprint);
        Assert.Equal(1, versions);
    }


    // 7. replace con thumbprint NUOVO su un record che ha target anche in un
    //    ambiente dove l'utente non e' ServerAdmin: 403 e nessuna versione.
    [Fact]
    public async Task Replace_with_a_new_thumbprint_on_a_shared_record_is_forbidden()
    {
        var suffix = "repl" + Guid.NewGuid().ToString("N")[..6];
        var seeded = await SeedAsync(suffix);
        using var admin = await ClientForAsync("tab.repl",
            seeded.ProviderEnvironmentId);

        // The certificate currently deployed here, with a target in a foreign
        // environment. Its own thumbprint is the OLD one; the replace brings a
        // NEW one, which is why a thumbprint lookup alone would skip the check.
        int sharedCertificateId;
        await using (var db = Db())
        {
            var foreignProvider = new Provider { Name = "Repl Foreign " + suffix };
            var foreignEnvironment = new EnvironmentDefinition
            {
                Name = "Repl Foreign Env " + suffix,
                Description = ""
            };
            db.Providers.Add(foreignProvider);
            db.EnvironmentDefinitions.Add(foreignEnvironment);
            await db.SaveChangesAsync();
            var foreign = new ProviderEnvironment
            {
                ProviderId = foreignProvider.Id,
                EnvironmentDefinitionId = foreignEnvironment.Id
            };
            db.ProviderEnvironments.Add(foreign);
            await db.SaveChangesAsync();

            var shared = new Certificate
            {
                Name = "Repl shared " + suffix,
                Source = "Imported",
                Status = "Valid",
                Subject = "",
                Issuer = "",
                SerialNumber = "",
                Thumbprint = "old-" + suffix,
                HasPrivateKey = true
            };
            db.Certificates.Add(shared);
            await db.SaveChangesAsync();
            db.CertificateVersions.Add(new CertificateVersion
            {
                CertificateId = shared.Id,
                Pem = "",
                Thumbprint = shared.Thumbprint,
                Issuer = "",
                Subject = "",
                Source = "Imported"
            });
            db.CertificateTargets.Add(new CertificateTarget
            {
                CertificateId = shared.Id,
                Host = $"repl-{suffix}.example",
                Port = 443,
                Source = "ProxyRoute",
                ProviderEnvironmentId = foreign.Id
            });
            // Deployed to this instance under the storage name the replace uses.
            db.CertificateDeployments.Add(new CertificateDeployment
            {
                CertificateId = shared.Id,
                Kind = "HaproxyStorage",
                HaproxyInstanceId = seeded.InstanceId,
                StorageName = "site.pem",
                Status = "Ok"
            });
            await db.SaveChangesAsync();
            sharedCertificateId = shared.Id;
        }

        using var newCertificate = SelfSigned($"repl-{suffix}.example", withKey: true);
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(
                System.Text.Encoding.UTF8.GetBytes(
                    $"{newCertificate.Pem}\n{newCertificate.KeyPem}")),
            "file", "site.pem");
        using var response = await SendFormAsync(
            admin,
            $"/api/haproxy/instances/{seeded.InstanceId}/certificates/site.pem",
            form, HttpMethod.Put);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_executor.Deployments);
        await using var check = Db();
        var versions = await check.CertificateVersions.CountAsync(x =>
            x.CertificateId == sharedCertificateId);
        Assert.Equal(1, versions);
    }

    // 8. certificato referenziato ma fuori dallo storage gestito: delete e
    //    replace devono rispondere 4xx con un messaggio chiaro, non 404/500.
    [Fact]
    public async Task Certificate_outside_the_managed_storage_is_refused_with_a_message()
    {
        var seeded = await SeedAsync("outside");
        _executor.UnmanagedCertificates.Add("external.pem");
        _executor.ReferencedPaths["external.pem"] =
            ["/etc/haproxy/certs/external.pem"];
        using var admin = await ClientForAsync("tab.outside",
            seeded.ProviderEnvironmentId);

        using var deleteResponse = await SendAsync(
            admin, HttpMethod.Delete,
            $"/api/haproxy/instances/{seeded.InstanceId}/certificates/external.pem");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, deleteResponse.StatusCode);
        var deleteBody = await deleteResponse.Content.ReadAsStringAsync();
        Assert.Contains("storage gestito", deleteBody);

        using var certificate = SelfSigned("outside.example", withKey: true);
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(
                System.Text.Encoding.UTF8.GetBytes(
                    $"{certificate.Pem}\n{certificate.KeyPem}")),
            "file", "external.pem");
        using var replaceResponse = await SendFormAsync(
            admin,
            $"/api/haproxy/instances/{seeded.InstanceId}/certificates/external.pem",
            form, HttpMethod.Put);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, replaceResponse.StatusCode);
        var replaceBody = await replaceResponse.Content.ReadAsStringAsync();
        Assert.Contains("storage gestito", replaceBody);
        Assert.Contains("/etc/haproxy/certs/external.pem", replaceBody);
    }

    private InfraOrgItDbContext Db() =>
        new(new DbContextOptionsBuilder<InfraOrgItDbContext>()
            .UseMySQL(_connectionString).Options);

    private sealed record Seeded(int ProviderEnvironmentId, int InstanceId,
        int CertificateId);

    private async Task<Seeded> SeedAsync(string suffix)
    {
        await using var db = Db();
        var provider = new Provider { Name = "Tab Provider " + suffix };
        var environment = new EnvironmentDefinition
        {
            Name = "Tab Env " + suffix,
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
            Name = "Tab proxy " + suffix,
            IpAddress = "10.90.0.1",
            Hostname = "tab.local"
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();
        var instance = new HaproxyInstance
        {
            ServerId = server.Id,
            Name = "hap-tab-" + suffix,
            BaseUrl = "http://127.0.0.1:5555",
            Transport = "SshForward",
            ApiVersion = "v3",
            // LoadCertificateTargetAsync rejects a stats-only instance or one
            // without Data Plane credentials before it reads the form, so the
            // tests must seed both to reach the behaviour under test.
            Username = "admin",
            EncryptedPassword = "x"
        };
        db.HaproxyInstances.Add(instance);
        await db.SaveChangesAsync();

        var certificate = new Certificate
        {
            Name = "Tab cert " + suffix,
            Source = "Imported",
            Status = "Valid",
            Subject = "",
            Issuer = "",
            SerialNumber = "",
            Thumbprint = "seed-" + suffix,
            HasPrivateKey = false
        };
        db.Certificates.Add(certificate);
        await db.SaveChangesAsync();
        db.CertificateVersions.Add(new CertificateVersion
        {
            CertificateId = certificate.Id,
            Pem = "",
            Thumbprint = certificate.Thumbprint,
            Issuer = "",
            Subject = "",
            Source = "Imported"
        });
        await db.SaveChangesAsync();

        return new Seeded(providerEnvironment.Id, instance.Id, certificate.Id);
    }

    private async Task<HttpClient> ClientForAsync(
        string username, int providerEnvironmentId)
    {
        await using var db = Db();
        var user = await db.Users.SingleOrDefaultAsync(x => x.Username == username);
        if (user is null)
        {
            user = new User { Username = username, Name = "Tab", Surname = "Test" };
            db.Users.Add(user);
            await db.SaveChangesAsync();
        }
        var group = new Group { Name = "G " + Guid.NewGuid().ToString("N")[..8] };
        db.Groups.Add(group);
        await db.SaveChangesAsync();
        db.GroupUsers.Add(new GroupUser { GroupsId = group.Id, UsersId = user.Id });
        var role = await db.Roles.SingleAsync(x => x.Name == "ServerAdmin");
        db.ProviderEnvironmentGroupRoles.Add(new ProviderEnvironmentGroupRole
        {
            ProviderEnvironmentId = providerEnvironmentId,
            GroupId = group.Id,
            RoleId = role.Id
        });
        await db.SaveChangesAsync();

        using var scope = _factory.Services.CreateScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionStore>();
        var sessionId = sessions.Create(new SessionData(
            username, "Tab", "Test", null,
            DateTimeOffset.UtcNow.AddHours(1), null, "csrf", ["ServerAdmin"]));
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("Cookie",
            $"{SessionCookie.Session(false)}={sessionId}");
        return client;
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string url)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        return await client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> SendFormAsync(
        HttpClient client, string url, MultipartFormDataContent form) =>
        SendFormAsync(client, url, form, HttpMethod.Post);

    private static async Task<HttpResponseMessage> SendFormAsync(
        HttpClient client,
        string url,
        MultipartFormDataContent form,
        HttpMethod method)
    {
        using var request = new HttpRequestMessage(method, url)
        {
            Content = form
        };
        request.Headers.Add("X-CSRF-Token", "csrf");
        request.Headers.Add("Origin", "http://localhost:3000");
        return await client.SendAsync(request);
    }

    private sealed record CertificateMaterial(
        string Pem, string? KeyPem, X509Certificate2 Certificate) : IDisposable
    {
        public void Dispose() => Certificate.Dispose();
    }

    private static CertificateMaterial SelfSigned(string host, bool withKey = false)
    {
        var rsa = RSA.Create(2048);
        try
        {
            var request = new CertificateRequest(
                $"CN={host}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(host);
            request.CertificateExtensions.Add(san.Build());
            var certificate = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90));
            return new CertificateMaterial(
                certificate.ExportCertificatePem(),
                withKey ? rsa.ExportPkcs8PrivateKeyPem() : null,
                certificate);
        }
        finally
        {
            rsa.Dispose();
        }
    }

    /// <summary>
    /// Stands in for the deployment service: never touches a node, but answers
    /// the referenced-certificate check the way the real one does and records
    /// what would have been deployed or removed.
    /// </summary>
    private sealed class RecordingDeploymentExecutor
        : ICertificateDeploymentExecutor
    {
        public bool ReferencesCertificate { get; set; }
        public List<CertificateDeployment> Deployments { get; } = [];
        public List<(int InstanceId, string StorageName)> Removals { get; } = [];

        /// <summary>Names the fake treats as outside the managed storage.</summary>
        public HashSet<string> UnmanagedCertificates { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Paths the fake says the configuration references per name.</summary>
        public Dictionary<string, List<string>> ReferencedPaths { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public Task<CertificateDeployment> ExecuteAsync(
            CertificateDeployment deployment,
            ClaimsPrincipal user,
            CancellationToken ct)
        {
            // Same guard the real service applies to a deploy: a certificate
            // whose configuration path is outside the managed storage cannot be
            // written from here.
            if (deployment.StorageName is string name &&
                UnmanagedCertificates.Contains(name))
                throw new InfraOrgIt.Api.BuildingBlocks.Errors.ApiException(
                    StatusCodes.Status422UnprocessableEntity,
                    "unprocessable",
                    "Il certificato non è nello storage gestito dalla Data Plane API " +
                    "dell'istanza: non è possibile sostituirlo o eliminarlo da qui." +
                    (ReferencedPaths.TryGetValue(name, out var paths)
                        ? $" La configurazione lo usa da: {string.Join(", ", paths)}."
                        : ""));
            deployment.Status = "Ok";
            deployment.LastDeployedAt = DateTime.UtcNow;
            deployment.LastDeployedBy = user.Identity?.Name;
            Deployments.Add(deployment);
            return Task.FromResult(deployment);
        }

        public Task RemoveFromStorageAsync(
            int haproxyInstanceId,
            string storageName,
            ClaimsPrincipal user,
            CancellationToken ct)
        {
            // Same order the real service applies: managed storage first, then
            // the referenced-certificate guard.
            if (UnmanagedCertificates.Contains(storageName))
                throw new InfraOrgIt.Api.BuildingBlocks.Errors.ApiException(
                    StatusCodes.Status422UnprocessableEntity,
                    "unprocessable",
                    "Il certificato non è nello storage gestito dalla Data Plane API " +
                    "dell'istanza: non è possibile sostituirlo o eliminarlo da qui." +
                    (ReferencedPaths.TryGetValue(storageName, out var paths)
                        ? $" La configurazione lo usa da: {string.Join(", ", paths)}."
                        : ""));
            if (ReferencesCertificate)
                throw new InfraOrgIt.Api.BuildingBlocks.Errors.ApiException(
                    StatusCodes.Status422UnprocessableEntity,
                    "unprocessable",
                    "Il certificato è referenziato da bind o crt-list: rimuovere i riferimenti prima di eliminarlo.");
            Removals.Add((haproxyInstanceId, storageName));
            return Task.CompletedTask;
        }
    }
}
