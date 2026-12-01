using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using InfraOrgIt.Api.BuildingBlocks.Auth;
using InfraOrgIt.Api.Features.Certificates;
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

/// <summary>
/// File deploy (HaproxyPath, NginxPath) over a migrated MySQL database, with the
/// SSH/SFTP transport faked in memory. Every host is a documentation name.
/// </summary>
public sealed class CertificateDeploymentFileApiTests : IAsyncLifetime
{
    private static readonly string TestCredentialKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private static readonly string TestKey =
        Convert.ToBase64String(Enumerable.Range(0, 32).Select(x => (byte)x).ToArray());

    private readonly FakeSsh _ssh = new();
    private string _connectionString = "";
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestMySql.CreateDatabaseAsync("CertificateDeployFileApi");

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
            builder.UseSetting("Certificates:ProbeEnabled", "false");
            builder.UseSetting("Certificates:CurrentKeyVersion", "1");
            builder.UseSetting("Certificates:KeyRetentionDays", "30");
            builder.UseSetting("Certificates:KeyEncryptionKeys:1", TestKey);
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
    public async Task Haproxy_path_uploads_the_combined_pem_and_reloads_haproxy()
    {
        var seeded = await SeedAsync();
        using var admin = await ClientForAsync("deploy.haproxy");

        var deploymentId = (await ReadAsync(await SendAsync(admin, HttpMethod.Post,
                $"/api/certificates/{seeded.CertificateId}/deployments", new
                {
                    kind = "HaproxyPath",
                    haproxyInstanceId = seeded.HaproxyInstanceId,
                    path = "/etc/ssl/haproxy/host.example.pem"
                })))
            .GetProperty("id").GetInt32();

        var body = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
            $"/api/certificates/{seeded.CertificateId}/deployments/{deploymentId}/deploy"));

        Assert.Equal("Ok", body.GetProperty("status").GetString());
        Assert.Equal("/etc/ssl/haproxy/host.example.pem",
            body.GetProperty("path").GetString());

        Assert.True(
            _ssh.Files.TryGetValue("/etc/ssl/haproxy/host.example.pem", out var pem),
            "Il PEM combinato deve essere caricato sul server.");
        Assert.Contains("-----BEGIN CERTIFICATE-----", pem, StringComparison.Ordinal);        Assert.Contains("-----BEGIN PRIVATE KEY-----", pem, StringComparison.Ordinal);
        Assert.Contains(_ssh.SudoCommands,
            x => x == "haproxy -c -f /etc/haproxy/haproxy.cfg && systemctl reload haproxy");
        Assert.Contains(_ssh.SudoCommands, x =>
            x.Contains("chmod 600 \"/etc/ssl/haproxy/host.example.pem\"", StringComparison.Ordinal));
        Assert.Contains(_ssh.SudoCommands, x =>
            x.Contains("chmod 600 \"/etc/ssl/haproxy/host.example.pem.bak\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Nginx_path_uploads_certificate_and_key_and_reloads_nginx()
    {
        var seeded = await SeedAsync();
        using var admin = await ClientForAsync("deploy.nginx");

        var deploymentId = (await ReadAsync(await SendAsync(admin, HttpMethod.Post,
                $"/api/certificates/{seeded.CertificateId}/deployments", new
                {
                    kind = "NginxPath",
                    serverId = seeded.ServerId,
                    path = "/etc/nginx/certs/host.example.pem",
                    keyPath = "/etc/nginx/certs/host.example.key"
                })))
            .GetProperty("id").GetInt32();

        var body = await ReadAsync(await SendAsync(admin, HttpMethod.Post,
            $"/api/certificates/{seeded.CertificateId}/deployments/{deploymentId}/deploy"));

        Assert.Equal("Ok", body.GetProperty("status").GetString());

        Assert.True(
            _ssh.Files.TryGetValue("/etc/nginx/certs/host.example.pem", out var cert),
            "Il certificato nginx deve essere caricato sul server.");
        Assert.Contains("-----BEGIN CERTIFICATE-----", cert, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", cert, StringComparison.Ordinal);

        Assert.True(
            _ssh.Files.TryGetValue("/etc/nginx/certs/host.example.key", out var key),
            "La chiave nginx deve essere caricata sul server.");
        Assert.StartsWith("-----BEGIN PRIVATE KEY-----", key);
        Assert.Equal(1, _ssh.SudoCommands.Count(x => x == "nginx -t && systemctl reload nginx"));
        Assert.Contains(_ssh.SudoCommands, x =>
            x.Contains("chmod 644 \"/etc/nginx/certs/host.example.pem\"", StringComparison.Ordinal));
        Assert.Contains(_ssh.SudoCommands, x =>
            x.Contains("chmod 600 \"/etc/nginx/certs/host.example.key\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reload_failure_restores_the_previous_files()
    {
        var seeded = await SeedAsync();
        using var admin = await ClientForAsync("deploy.rollback");
        const string path = "/etc/ssl/haproxy/host.example.pem";
        _ssh.Files[path] = "OLD CONTENT";
        _ssh.SudoFailures = 1;

        var deploymentId = (await ReadAsync(await SendAsync(admin, HttpMethod.Post,
                $"/api/certificates/{seeded.CertificateId}/deployments", new
                {
                    kind = "HaproxyPath",
                    haproxyInstanceId = seeded.HaproxyInstanceId,
                    path
                })))
            .GetProperty("id").GetInt32();

        var response = await SendAsync(admin, HttpMethod.Post,
            $"/api/certificates/{seeded.CertificateId}/deployments/{deploymentId}/deploy");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("OLD CONTENT", _ssh.Files[path]);
        Assert.Equal("OLD CONTENT", _ssh.Files[path + ".bak"]);

        var detail = await ReadAsync(
            await admin.GetAsync($"/api/certificates/{seeded.CertificateId}"));
        var deployment = detail.GetProperty("deployments")[0];
        Assert.Equal("Error", deployment.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.String,
            deployment.GetProperty("lastError").ValueKind);
    }

    private async Task<SeededDeployment> SeedAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();
        var cipher = scope.ServiceProvider.GetRequiredService<CertificateKeyCipher>();

        var provider = new Provider { Name = "Deploy Provider " + suffix };
        var environment = new EnvironmentDefinition
        {
            Name = "Deploy Env " + suffix,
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

        var credential = new ServerCredential
        {
            Name = "cred-" + suffix,
            Username = "root",
            AuthType = "Password",
            EncryptedSecret = ""
        };
        db.ServerCredentials.Add(credential);
        await db.SaveChangesAsync();

        var server = new Server
        {
            ProviderEnvironmentId = providerEnvironment.Id,
            Name = "deploy-srv-" + suffix,
            IpAddress = "203.0.113.10",
            Hostname = "host.example",
            CredentialId = credential.Id
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();

        var instance = new HaproxyInstance
        {
            ServerId = server.Id,
            Name = "haproxy-test",
            BaseUrl = "http://127.0.0.1:5555",
            Transport = "Direct",
            ApiHost = "127.0.0.1",
            ApiPort = 5555,
            ApiVersion = "auto",
            MonitoringChoice = "Enabled",
            DiscoverySource = "Auto",
            DiscoveryStatus = "Ready"
        };
        db.HaproxyInstances.Add(instance);
        await db.SaveChangesAsync();

        var (pem, keyPem, notBefore, notAfter, thumbprint) = CreateCertificate();
        var now = DateTime.UtcNow;
        var certificate = new Certificate
        {
            Name = "Certificato host.example",
            Source = "Imported",
            Status = CertificateProbe.CertificateStatus(notAfter, now, 30),
            Subject = "CN=host.example",
            Issuer = "CN=host.example",
            SerialNumber = "01",
            Thumbprint = thumbprint,
            NotBefore = notBefore,
            NotAfter = notAfter,
            SubjectAlternativeNames = "host.example",
            KeyAlgorithm = "RSA",
            HasPrivateKey = true
        };
        db.Certificates.Add(certificate);
        await db.SaveChangesAsync();

        var version = new CertificateVersion
        {
            CertificateId = certificate.Id,
            Pem = pem,
            Thumbprint = thumbprint,
            NotBefore = notBefore,
            NotAfter = notAfter,
            Issuer = certificate.Issuer,
            Subject = certificate.Subject,
            Source = certificate.Source
        };
        db.CertificateVersions.Add(version);
        await db.SaveChangesAsync();

        var (ciphertext, keyVersion) = cipher.Encrypt(keyPem);
        db.CertificateKeys.Add(new CertificateKey
        {
            CertificateId = certificate.Id,
            CertificateVersionId = version.Id,
            Ciphertext = ciphertext,
            KeyVersion = keyVersion,
            Purpose = "Deploy",
            RetainUntil = now.AddDays(30)
        });
        await db.SaveChangesAsync();

        return new SeededDeployment(
            certificate.Id, instance.Id, providerEnvironment.Id, server.Id);
    }

    private async Task<HttpClient> ClientForAsync(string username)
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

        var systemAdmin = await db.Roles.SingleAsync(x => x.Name == "SystemAdmin");
        if (!await db.RoleUsers.AnyAsync(
                x => x.RolesId == systemAdmin.Id && x.UsersId == user.Id))
        {
            db.RoleUsers.Add(new RoleUser { RolesId = systemAdmin.Id, UsersId = user.Id });
            await db.SaveChangesAsync();
        }

        // ServerAdmin on every environment created by the tests of this class.
        var serverAdmin = await db.Roles.SingleAsync(x => x.Name == "ServerAdmin");
        var group = new Group { Name = "Deploy " + Guid.NewGuid().ToString("N")[..8] };
        db.Groups.Add(group);
        await db.SaveChangesAsync();

        db.GroupUsers.Add(new GroupUser { GroupsId = group.Id, UsersId = user.Id });
        foreach (var environmentId in await db.ProviderEnvironments
                     .Select(x => x.Id).ToListAsync())
        {
            db.ProviderEnvironmentGroupRoles.Add(new ProviderEnvironmentGroupRole
            {
                ProviderEnvironmentId = environmentId,
                GroupId = group.Id,
                RoleId = serverAdmin.Id
            });
        }

        await db.SaveChangesAsync();

        var sessions = scope.ServiceProvider.GetRequiredService<ISessionStore>();
        var sessionId = sessions.Create(new SessionData(
            username, "Test", "User", null,
            DateTimeOffset.UtcNow.AddHours(1), null, "csrf", ["SystemAdmin"]));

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
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonSerializer.Deserialize<JsonElement>(text,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    private static (string Pem, string KeyPem, DateTime NotBefore, DateTime NotAfter,
        string Thumbprint) CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=host.example", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("host.example");
        request.CertificateExtensions.Add(san.Build());

        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return (certificate.ExportCertificatePem(),
            rsa.ExportPkcs8PrivateKeyPem(),
            certificate.NotBefore.ToUniversalTime(),
            certificate.NotAfter.ToUniversalTime(),
            CertificateProbe.ThumbprintOf(certificate));
    }

    private sealed record SeededDeployment(
        int CertificateId,
        int HaproxyInstanceId,
        int ProviderEnvironmentId,
        int ServerId);

    /// <summary>
    /// SSH and SFTP transport kept in memory: uploads land in <see cref="Files"/>,
    /// commands in <see cref="SudoCommands"/>; no host is contacted.
    /// </summary>
    private sealed class FakeSsh : ISshConnector
    {
        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);
        public List<string> SudoCommands { get; } = [];
        /// <summary>Number of leading reload commands that fail with exit code 1.</summary>
        public int SudoFailures { get; set; }

        public Task<ISshSession> ConnectAsync(Server server, CancellationToken ct) =>
            Task.FromResult<ISshSession>(new Session(this));

        public Task<IFileTransferSession> OpenSftpAsync(
            Server server, ServerCredential credential, int port, CancellationToken ct) =>
            Task.FromResult<IFileTransferSession>(new SftpSession(this));

        private sealed class Session(FakeSsh owner) : ISshSession
        {
            public Task<SshCommandResult> RunAsync(
                string script, TimeSpan timeout, CancellationToken ct) =>
                Task.FromResult(new SshCommandResult(0, ""));

            public Task<SshCommandResult> RunSudoAsync(
                string script, string? password, TimeSpan timeout, CancellationToken ct)
            {
                owner.SudoCommands.Add(script);
                if (owner.SudoFailures > 0 &&
                    script.Contains("systemctl reload", StringComparison.Ordinal))
                {
                    owner.SudoFailures--;
                    return Task.FromResult(new SshCommandResult(1, "reload failed"));
                }

                return Task.FromResult(new SshCommandResult(0, ""));
            }

            public Task<IShellSession> OpenShellAsync(
                uint columns, uint rows, CancellationToken ct) =>
                throw new NotSupportedException();

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class SftpSession(FakeSsh owner) : IFileTransferSession
        {
            public string HomePath => "/";

            public Task<IReadOnlyList<RemoteFileEntry>> ListAsync(
                string path, CancellationToken ct) =>
                Task.FromResult<IReadOnlyList<RemoteFileEntry>>([]);

            public Task DownloadAsync(
                string path, Stream destination, CancellationToken ct)
            {
                if (!owner.Files.TryGetValue(path, out var content))
                    throw new IOException($"File non trovato: {path}");

                var bytes = Encoding.UTF8.GetBytes(content);
                return destination.WriteAsync(bytes, ct).AsTask();
            }

            public async Task UploadAsync(
                string path, Stream source, CancellationToken ct)
            {
                using var reader = new StreamReader(
                    source, Encoding.UTF8, leaveOpen: true);
                owner.Files[path] = await reader.ReadToEndAsync(ct);
            }

            public Task CreateDirectoryAsync(string path, CancellationToken ct) =>
                Task.CompletedTask;

            public Task RenameAsync(
                string path, string newPath, bool isDirectory, CancellationToken ct)
            {
                if (owner.Files.Remove(path, out var content))
                    owner.Files[newPath] = content;
                return Task.CompletedTask;
            }

            public Task DeleteAsync(string path, bool isDirectory, CancellationToken ct)
            {
                owner.Files.Remove(path);
                return Task.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
