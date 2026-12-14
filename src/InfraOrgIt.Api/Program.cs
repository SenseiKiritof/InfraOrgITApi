using InfraOrgIt.Api.BuildingBlocks.Audit;
using InfraOrgIt.Api.BuildingBlocks.Auth;
using InfraOrgIt.Api.BuildingBlocks.Authorization;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.BuildingBlocks.Http;
using InfraOrgIt.Api.BuildingBlocks.Security;
using InfraOrgIt.Api.Features.Admin;
using InfraOrgIt.Api.Features.Settings;
using InfraOrgIt.Api.Features.Audit;
using InfraOrgIt.Api.Features.Auth;
using InfraOrgIt.Api.Features.Catalog;
using InfraOrgIt.Api.Features.Certificates;
using InfraOrgIt.Api.Features.Data;
using InfraOrgIt.Api.Features.Devices;
using InfraOrgIt.Api.Features.Haproxy;
using InfraOrgIt.Api.Features.Inventory;
using InfraOrgIt.Api.Features.Mcp;
using InfraOrgIt.Api.Features.Menus;
using InfraOrgIt.Api.Features.Monitoring;
using InfraOrgIt.Api.Features.Remote;
using InfraOrgIt.Api.Features.ServerAccess;
using InfraOrgIt.Api.Features.Session;
using InfraOrgIt.Api.Features.Topology;
using InfraOrgIt.Api.Features.Tunnels;
using InfraOrgIt.Api.Features.Users;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Health;
using InfraOrgIt.Api.Infrastructure.Files;
using InfraOrgIt.Api.Infrastructure.Ssh;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.OpenApi;
using ModelContextProtocol.AspNetCore;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using SSecureUtils.Extensions;
using System.Diagnostics;
using System.Net;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

var secureSettingsFile = $"appsettings.{builder.Environment.EnvironmentName}.Secure.json";
var secureSettingsPath = Path.Combine(builder.Environment.ContentRootPath, secureSettingsFile);
if (File.Exists(secureSettingsPath))
{
    var encryptionKey = builder.Configuration["ENC_KEY"];
    if (string.IsNullOrWhiteSpace(encryptionKey))
        throw new InvalidOperationException($"{secureSettingsFile} esiste ma ENC_KEY non è impostata.");

    builder.Configuration.AddSecureConfig(secureSettingsFile, encryptionKey);
}

if (!builder.Environment.IsDevelopment())
{
    builder.Logging.ClearProviders();
    builder.Logging.AddJsonConsole(options =>
    {
        options.IncludeScopes = true;
        options.UseUtcTimestamp = true;
        options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
    });
    builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);
}

var localMode = builder.Configuration.GetValue("Local:Enabled", false);
if (localMode)
{
    // Local mode never talks to Keycloak. Keep the OIDC options valid for the
    // shared services without requiring dummy environment variables.
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Oidc:Issuer"] = "https://localhost.invalid/realms/infraorgit",
        ["Oidc:ClientId"] = "infraorgit",
        ["Oidc:DesktopClientId"] = "infraorgit-mcp-desktop",
        ["Oidc:RedirectUri"] = "http://127.0.0.1/auth/callback",
    });
}
var databaseProvider = builder.Configuration["Database:Provider"]
                       ?? (localMode ? "Sqlite" : "MySql");
if (string.Equals(databaseProvider, "Sqlite", StringComparison.OrdinalIgnoreCase))
{
    var sqliteConnection =
        builder.Configuration.GetConnectionString("Sqlite")
        ?? throw new InvalidOperationException(
            "ConnectionStrings:Sqlite non configurata per la modalità locale.");
    builder.Services.AddDbContext<SqliteInfraOrgItDbContext>(
        options => options.UseSqlite(sqliteConnection));
    builder.Services.AddScoped<InfraOrgItDbContext>(
        provider => provider.GetRequiredService<SqliteInfraOrgItDbContext>());
}
else
{
    var connectionString = builder.Configuration.GetConnectionString("MySql")
                           ?? throw new InvalidOperationException(
                               "ConnectionStrings:MySql non configurata. Usare env ConnectionStrings__MySql o user-secrets.");
    builder.Services.AddDbContext<InfraOrgItDbContext>(
        options => options.UseMySQL(connectionString));
}
builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer((document, _, _) =>
    {
        var components = document.Components ??= new OpenApiComponents();
        components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        components.SecuritySchemes["session"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            In = ParameterLocation.Cookie,
            Name = "infraorgit_session",
            Description = "Cookie di sessione BFF (HttpOnly); in produzione prefisso __Host-."
        };
        components.SecuritySchemes["csrf"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            In = ParameterLocation.Header,
            Name = "X-CSRF-Token",
            Description = "Token CSRF richiesto dalle mutazioni autenticate."
        };
        components.SecuritySchemes["bearer"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "API token or OIDC access token",
            Description = "Token personale InfraOrgIT (itk_) o access token OIDC."
        };

        var session = new OpenApiSecuritySchemeReference("session", document);
        var csrfScheme = new OpenApiSecuritySchemeReference("csrf", document);
        var bearer = new OpenApiSecuritySchemeReference("bearer", document);

        foreach (var path in document.Paths)
        {
            if (path.Key == "/" ||
                path.Key.StartsWith("/auth/", StringComparison.Ordinal) ||
                path.Key.StartsWith("/health/", StringComparison.Ordinal) ||
                path.Key == "/api/desktop/downloads/{token}")
                continue;

            if (path.Value is null)
                continue;

            var operations = path.Value.Operations;
            if (operations is null)
                continue;

            if (path.Key == "/api/desktop/downloads/capabilities")
            {
                foreach (var operation in operations)
                {
                    operation.Value.Security ??= [];
                    operation.Value.Security.Add(
                        new OpenApiSecurityRequirement { [session] = [] });
                    operation.Value.Security.Add(
                        new OpenApiSecurityRequirement { [bearer] = [] });
                }

                continue;
            }

            foreach (var operation in operations)
            {
                var requirement = new OpenApiSecurityRequirement { [session] = [] };
                if (operation.Key == HttpMethod.Post || operation.Key == HttpMethod.Put ||
                    operation.Key == HttpMethod.Patch || operation.Key == HttpMethod.Delete)
                    requirement[csrfScheme] = [];

                operation.Value.Security ??= [];
                operation.Value.Security.Add(requirement);
            }
        }

        return Task.CompletedTask;
    });
});
var healthChecks = builder.Services
    .AddHealthChecks()
    .AddDbContextCheck<InfraOrgItDbContext>(
        localMode ? "database" : "mysql", tags: ["ready"]);
if (!localMode)
    healthChecks.AddCheck<KeycloakHealthCheck>("keycloak", tags: ["ready"]);

if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
{
    builder.Services
        .AddOpenTelemetry()
        .ConfigureResource(resource => resource.AddService("infraorgit"))
        .WithTracing(tracing => tracing
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddOtlpExporter())
        .WithMetrics(metrics => metrics
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddOtlpExporter());
}

var dataProtection = builder.Services.AddDataProtection().SetApplicationName("InfraOrgIT");
if (builder.Configuration["DataProtection:KeysPath"] is { Length: > 0 } keysPath)
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysPath));

if (string.Equals(databaseProvider, "Sqlite", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddScoped<ISessionStore, LocalSessionStore>();
else
    builder.Services.AddScoped<ISessionStore, MySqlSessionStore>();
builder.Services.AddOptions<SessionStoreOptions>()
    .Bind(builder.Configuration.GetSection(SessionStoreOptions.SectionName))
    .Validate(o => o.MaxSessionsPerUser is >= 1 and <= 100, "MaxSessionsPerUser tra 1 e 100.")
    .ValidateOnStart();
builder.Services.AddSingleton<LoginStateProtector>();
builder.Services.AddScoped<UserProvisioningService>();
builder.Services.AddScoped<MenuService>();
builder.Services.AddScoped<EnvironmentAccessService>();
builder.Services.AddScoped<ConnectionPolicyService>();
builder.Services.AddScoped<IAuditService, AuditService>();
builder.Services.AddHostedService<TunnelSessionCleanupService>();
builder.Services.AddOptions<AuditRetentionOptions>()
    .Bind(builder.Configuration.GetSection(AuditRetentionOptions.SectionName))
    .Validate(o => o.RetentionDays is >= 1 and <= 3650, "Audit:RetentionDays tra 1 e 3650.")
    .ValidateOnStart();
builder.Services.AddHostedService<AuditRetentionService>();
builder.Services.AddHostedService<HaproxyRetentionService>();
builder.Services.AddOptions<AuditAnchorOptions>()
    .Bind(builder.Configuration.GetSection(AuditAnchorOptions.SectionName))
    .Validate(o => o.IntervalMinutes is >= 1 and <= 1440,
        "Audit:Anchor:IntervalMinutes tra 1 e 1440.")
    .Validate(o => !o.Enabled || IsHttpsUrl(o.WebhookUrl),
        "Audit:Anchor:WebhookUrl deve essere un URL HTTPS assoluto quando l'ancoraggio è attivo.")
    .Validate(o => !o.Enabled || !string.IsNullOrWhiteSpace(o.HmacKey),
        "Audit:Anchor:HmacKey mancante quando l'ancoraggio è attivo.")
    .Validate(o => !o.Enabled || !string.IsNullOrWhiteSpace(o.InstanceId),
        "Audit:Anchor:InstanceId mancante quando l'ancoraggio è attivo.")
    .ValidateOnStart();
builder.Services.AddScoped<IAuditAnchorSource, AuditAnchorSource>();
builder.Services.AddScoped<AuditAnchorRunner>();
builder.Services.AddHttpClient<AuditAnchorPublisher>(
    client => client.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddHostedService<AuditAnchorService>();
builder.Services.AddScoped<ReachabilityRunner>();
builder.Services.AddScoped<ApplicationActionRunner>();
builder.Services.AddScoped<ServerActionRunner>();
builder.Services.AddScoped<McpGrantService>();
builder.Services.AddScoped<McpAgentService>();
builder.Services.AddScoped<ApiTokenService>();
builder.Services
    .AddMcpServer()
    .WithHttpTransport(options => options.Stateless = true)
    .WithToolsFromAssembly(
        toolAssembly: typeof(InfraOrgIt.Api.Features.Mcp.InventoryTools).Assembly,
        serializerOptions: InfraOrgIt.Api.Features.Mcp.McpJson.Options)
    .WithResourcesFromAssembly()
    .WithPromptsFromAssembly();
builder.Services.AddSingleton<ConsoleSessionRegistry>();
builder.Services.AddScoped<TopologyService>();
builder.Services.AddScoped<DiagramService>();
builder.Services.AddHttpClient<OidcClient>(client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddHttpClient<DesktopOidcClient>(client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddHttpClient("application-api", client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddHttpClient("endoflife", client =>
{
    client.BaseAddress = new Uri("https://endoflife.date/api/");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<IEndOfLifeCatalog, EndOfLifeCatalog>();
builder.Services.AddScoped<ServerOsUpdateChecker>();
builder.Services.AddSingleton<ServerOsUpdateRunner>();
builder.Services.AddHostedService<ServerOsUpdateService>();
builder.Services.AddSingleton<HaproxyDiscoveryRunner>();
builder.Services.AddHostedService<HaproxyDiscoveryService>();
builder.Services.AddScoped<HaproxyClientFactory>();
builder.Services.AddSingleton<HaproxyClusterLocks>();
builder.Services.AddScoped<HaproxyStatsClientFactory>();
builder.Services.AddScoped<HaproxyServerActionRunner>();
builder.Services.AddSingleton<HaproxyClientCache>();
builder.Services.AddSingleton<HaproxyMetricsCache>();
builder.Services.AddSingleton<HaproxyMetricsRunner>();
builder.Services.AddHostedService<HaproxyMetricsService>();
builder.Services.AddHostedService<HaproxyProtocolMetricsService>();
builder.Services.AddSingleton<HaproxyRefreshRunner>();
builder.Services.AddHostedService<HaproxyRefreshService>();
builder.Services.AddOptions<HostMonitoringOptions>()
    .Bind(builder.Configuration.GetSection(HostMonitoringOptions.SectionName));
builder.Services.AddSingleton<HostMetricsCache>();
builder.Services.AddSingleton<HostMetricsRunner>();
builder.Services.AddHostedService<HostMetricsService>();
builder.Services.AddOptions<CertificateOptions>()
    .Bind(builder.Configuration.GetSection(CertificateOptions.SectionName));
builder.Services.AddOptions<AcmeOptions>()
    .Bind(builder.Configuration.GetSection(AcmeOptions.SectionName));
builder.Services.AddSingleton<IAcmeProvider, CertesAcmeProvider>();
builder.Services.AddHttpClient("acme-challenge",
        client => client.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        // A challenge webhook must not follow redirects to an unvetted host.
        AllowAutoRedirect = false,
        UseProxy = false
    });
builder.Services.AddScoped<IAcmeChallengePublisher>(sp =>
{
    var acme = sp.GetRequiredService<IOptions<AcmeOptions>>().Value;
    if (string.Equals(acme.Publisher, "Webhook", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(acme.WebhookUrl))
        return new WebhookAcmeChallengePublisher(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("acme-challenge"),
            sp.GetRequiredService<IOptions<AcmeOptions>>(),
            sp.GetRequiredService<ILogger<WebhookAcmeChallengePublisher>>());

    return new ManualAcmeChallengePublisher(
        sp.GetRequiredService<ILogger<ManualAcmeChallengePublisher>>());
});
builder.Services.AddScoped<AcmeOrderService>();
builder.Services.AddScoped<ICertificateProbe, CertificateProbe>();
builder.Services.AddScoped<CertificateInventoryService>();
builder.Services.AddScoped<ICertificateDeploymentExecutor, CertificateDeploymentService>();
builder.Services.AddScoped<CertificateImportService>();
builder.Services.AddSingleton<CertificateKeyCipher>();
builder.Services.AddSingleton<CertificateRefreshRunner>();
builder.Services.AddHostedService<CertificateProbeService>();
builder.Services.AddSingleton<AcmeRenewalRunner>();
builder.Services.AddHostedService<AcmeRenewalService>();
builder.Services.AddSingleton<CertificateKeyCleanupRunner>();
builder.Services.AddHostedService<CertificateKeyCleanupService>();
builder.Services.AddSingleton<CertificateKeyRewrapRunner>();
builder.Services.AddHostedService<CertificateKeyRewrapService>();
builder.Services.AddHttpClient("application-api-insecure")
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback =
            HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
    })
    .ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<IConfigurationManager<OpenIdConnectConfiguration>>(sp =>
{
    var oidc = sp.GetRequiredService<IOptions<OidcOptions>>().Value;
    return new ConfigurationManager<OpenIdConnectConfiguration>(
        oidc.DiscoveryEndpoint,
        new OpenIdConnectConfigurationRetriever(),
        new HttpDocumentRetriever
        {
            RequireHttps = !builder.Environment.IsDevelopment() && !oidc.AllowInsecureInternalDiscovery
        });
});
builder.Services.AddSingleton<IOidcIdentityValidator, OidcIdentityValidator>();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddFixedWindowLimiter("auth-login", limiter =>
    {
        limiter.PermitLimit = 120;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
    });
    options.AddPolicy("auth-callback", context => Partition(ClientKey(context), 30));
    options.AddPolicy("auth-desktop-session", context => Partition(ClientKey(context), 30));
    options.AddPolicy("remote-run", context => Partition(UserKey(context), 30));
    // 22 istanze e due tab: il bulk manda una richiesta per server.
    options.AddPolicy("haproxy-read", context => Partition(UserKey(context), 600));
    options.AddPolicy("haproxy-action", context => Partition(UserKey(context), 240));
    options.AddPolicy("haproxy-apply", context => Partition(UserKey(context), 10));
    options.AddPolicy("reachability", context => Partition(UserKey(context), 10));
    options.AddPolicy("console", context => Partition(UserKey(context), 5));
    options.AddPolicy("files", context => Partition(UserKey(context), 60));
    options.AddPolicy("certificates", context => Partition(UserKey(context), 60));
    options.AddPolicy("desktop-download", context => Partition(ClientKey(context), 120));
    options.AddPolicy("mcp", context => Partition(ActorKey(context), 120));
    options.AddPolicy("tunnels", context => Partition(ActorKey(context), 120));
    options.AddPolicy("tunnel-relay", context => Partition(ActorKey(context), 600));
    options.OnRejected = (context, _) =>
    {
        var seconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
            ? Math.Max((int)Math.Ceiling(retryAfter.TotalSeconds), 1)
            : 60;
        context.HttpContext.Response.Headers.RetryAfter = seconds.ToString();
        return ValueTask.CompletedTask;
    };
});

var forwardedNetworks = builder.Configuration["ForwardedHeaders:KnownNetworks"];
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor |
                               ForwardedHeaders.XForwardedProto |
                               ForwardedHeaders.XForwardedHost;
    if (string.IsNullOrWhiteSpace(forwardedNetworks))
        return;

    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    foreach (var network in forwardedNetworks.Split(
                 ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
});

builder.Services.AddOptions<AuthOptions>()
    .Bind(builder.Configuration.GetSection("Auth"))
    .Validate(o => o.DesktopSessionDays is >= 1 and <= 90, "Auth:DesktopSessionDays tra 1 e 90.")
    .ValidateOnStart();
builder.Services.AddOptions<LocalOptions>()
    .Bind(builder.Configuration.GetSection("Local"))
    .Validate(o => !o.Enabled || o.BootstrapSecret.Length >= 16,
        "Local:BootstrapSecret deve avere almeno 16 caratteri.")
    .ValidateOnStart();
builder.Services.AddOptions<OidcOptions>()
    .Bind(builder.Configuration.GetSection("Oidc"))
    .Validate(o => Uri.TryCreate(o.Issuer, UriKind.Absolute, out _), "Oidc:Issuer non è un URI assoluto.")
    .Validate(o => !string.IsNullOrWhiteSpace(o.ClientId), "Oidc:ClientId mancante.")
    .Validate(o => !string.IsNullOrWhiteSpace(o.DesktopClientId), "Oidc:DesktopClientId mancante.")
    .Validate(o => Uri.TryCreate(o.RedirectUri, UriKind.Absolute, out _), "Oidc:RedirectUri non è un URI assoluto.")
    .Validate(o => string.IsNullOrWhiteSpace(o.InternalIssuer) ||
                   Uri.TryCreate(o.InternalIssuer, UriKind.Absolute, out _),
        "Oidc:InternalIssuer non è un URI assoluto.")
    .ValidateOnStart();
builder.Services.AddOptions<ServerAccessOptions>()
    .Bind(builder.Configuration.GetSection(ServerAccessOptions.SectionName))
    .Validate(o => o.CredentialKeys.Count > 0, "ServerAccess:CredentialKeys mancante.")
    .Validate(o => o.CredentialKeys.Values.All(IsCredentialKey), "Ogni CredentialKeys deve essere base64 di 32 byte.")
    .Validate(o => o.CredentialKeys.ContainsKey(o.CurrentKeyVersion.ToString()),
        "ServerAccess:CurrentKeyVersion non ha una chiave corrispondente.")
    .Validate(o => o.CommandTimeoutMinutes is >= 1 and <= 60, "CommandTimeoutMinutes tra 1 e 60.")
    .Validate(o => o.MaxOutputBytes is >= 1_024 and <= 10_485_760, "MaxOutputBytes tra 1 KB e 10 MB.")
    .Validate(o => o.MaxAuditOutputBytes is >= 1_024 && o.MaxAuditOutputBytes <= o.MaxOutputBytes,
        "MaxAuditOutputBytes tra 1 KB e MaxOutputBytes.")
    .ValidateOnStart();
builder.Services.AddSingleton<CredentialCipher>();
builder.Services.AddScoped<ServerCredentialResolver>();
builder.Services.AddScoped<ISshConnector, SshConnector>();
builder.Services.AddOptions<FileTransferOptions>()
    .Bind(builder.Configuration.GetSection(FileTransferOptions.SectionName));
builder.Services.AddScoped<IFileTransferConnector, FileTransferConnector>();
builder.Services.AddOptions<DesktopDownloadsOptions>()
    .Bind(builder.Configuration.GetSection(DesktopDownloadsOptions.SectionName))
    .Validate(o => o.TicketLifetimeSeconds is >= 1 and <= 3600,
        "DesktopDownloads:TicketLifetimeSeconds tra 1 e 3600.")
    .Validate(o => o.RetentionDays is >= 1 and <= 365,
        "DesktopDownloads:RetentionDays tra 1 e 365.")
    .Validate(o => o.CleanupIntervalMinutes is >= 15 and <= 10080,
        "DesktopDownloads:CleanupIntervalMinutes tra 15 e 10080.")
    .Validate(o => string.IsNullOrWhiteSpace(o.PublicBaseUrl) ||
                   (Uri.TryCreate(o.PublicBaseUrl, UriKind.Absolute, out var publicBase) &&
                    (publicBase.Scheme == Uri.UriSchemeHttp ||
                     publicBase.Scheme == Uri.UriSchemeHttps)),
        "DesktopDownloads:PublicBaseUrl deve essere un URI HTTP(S) assoluto.")
    .ValidateOnStart();
builder.Services.AddHostedService<DownloadTicketRetentionService>();
builder.Services.AddOptions<FrontendOptions>()
    .Bind(builder.Configuration.GetSection("Frontend"))
    .Validate(o => Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _), "Frontend:BaseUrl non è un URI assoluto.")
    .ValidateOnStart();

var authentication = builder.Services
    .AddAuthentication(SessionAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, SessionAuthenticationHandler>(
        SessionAuthenticationHandler.SchemeName, _ => { })
    .AddScheme<AuthenticationSchemeOptions, ApiTokenAuthenticationHandler>(
        ApiTokenAuthenticationHandler.SchemeName, _ => { });

var mcpOidcAuthority = builder.Configuration["Mcp:Oidc:Authority"];
var mcpOidcConfigured = !string.IsNullOrWhiteSpace(mcpOidcAuthority);
if (mcpOidcConfigured)
{
    authentication.AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, options =>
    {
        options.Authority = mcpOidcAuthority;
        var metadataAddress = builder.Configuration["Mcp:Oidc:MetadataAddress"];
        if (!string.IsNullOrWhiteSpace(metadataAddress))
            options.MetadataAddress = metadataAddress;
        options.RequireHttpsMetadata = builder.Configuration.GetValue(
            "Mcp:Oidc:RequireHttpsMetadata", true);
        options.Audience = builder.Configuration["Mcp:Oidc:Audience"];
        options.MapInboundClaims = false;
        options.TokenValidationParameters.NameClaimType = "preferred_username";
        var issuer = builder.Configuration["Mcp:Oidc:Issuer"];
        if (!string.IsNullOrWhiteSpace(issuer))
            options.TokenValidationParameters.ValidIssuer = issuer;
    });
}

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("Session", policy =>
    {
        policy.AddAuthenticationSchemes(SessionAuthenticationHandler.SchemeName)
            .RequireAuthenticatedUser();
    });

    options.AddPolicy("Mcp", policy =>
    {
        var schemes = new List<string>
        {
            ApiTokenAuthenticationHandler.SchemeName
        };
        if (mcpOidcConfigured)
            schemes.Add(JwtBearerDefaults.AuthenticationScheme);
        policy.AddAuthenticationSchemes([.. schemes])
            .RequireAuthenticatedUser()
            .RequireAssertion(context =>
                HasScope(context.User, "mcp:read", "mcp:operate"));
    });

    options.AddPolicy("Tunnel", policy =>
    {
        var schemes = new List<string>
        {
            ApiTokenAuthenticationHandler.SchemeName
        };
        if (mcpOidcConfigured)
            schemes.Add(JwtBearerDefaults.AuthenticationScheme);
        schemes.Add(SessionAuthenticationHandler.SchemeName);
        policy.AddAuthenticationSchemes([.. schemes])
            .RequireAuthenticatedUser()
            .RequireAssertion(context =>
                // The desktop can reuse the BFF session from the instance tab
                // instead of asking for a second device-flow login. Bearer
                // tokens still need the explicit tunnels:operate scope.
                HasScope(context.User, "tunnels:operate") ||
                context.User.Identities.Any(identity =>
                    identity.AuthenticationType == SessionAuthenticationHandler.SchemeName));
    });

    options.AddPolicy("Desktop", policy =>
    {
        // Scheme order matters for the anonymous challenge: the API token and
        // OIDC handlers only set 401, while the session handler writes a
        // problem body that starts the response. The body writer must run last.
        var schemes = new List<string>
        {
            ApiTokenAuthenticationHandler.SchemeName
        };
        if (mcpOidcConfigured)
            schemes.Add(JwtBearerDefaults.AuthenticationScheme);
        schemes.Add(SessionAuthenticationHandler.SchemeName);
        policy.AddAuthenticationSchemes([.. schemes])
            .RequireAuthenticatedUser();
    });
});
builder.Services.AddMemoryCache();
builder.Services.AddProblemDetails();
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.Services.AddExceptionHandler<ApiExceptionHandler>();

var app = builder.Build();

if (args.Contains("migrate", StringComparer.Ordinal))
{
    using var migrateScope = app.Services.CreateScope();
    await migrateScope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>().Database.MigrateAsync();
    Console.WriteLine("Migrazioni applicate.");
    return;
}

if (app.Environment.IsDevelopment() || localMode)
{
    using var scope = app.Services.CreateScope();
    scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>().Database.Migrate();
}

app.UseForwardedHeaders();

// RFC 9728: point bearer clients at the protected-resource metadata document.
// The public origin comes from Mcp:PublicUrl when configured, otherwise the SPA origin.
if (!Uri.TryCreate(builder.Configuration["Mcp:PublicUrl"], UriKind.Absolute, out var metadataOrigin) &&
    !Uri.TryCreate(builder.Configuration["Frontend:BaseUrl"], UriKind.Absolute, out metadataOrigin))
    throw new InvalidOperationException(
        "Mcp:PublicUrl o Frontend:BaseUrl deve essere un URI assoluto.");

var protectedResourceMetadataUrl =
    $"{metadataOrigin!.GetLeftPart(UriPartial.Authority)}/.well-known/oauth-protected-resource";
var mcpChallenge =
    $"Bearer resource_metadata=\"{protectedResourceMetadataUrl.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";

app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/mcp"))
    {
        context.Response.OnStarting(() =>
        {
            if (context.Response.StatusCode == StatusCodes.Status401Unauthorized)
            {
                // Replace the bare challenge emitted by the authentication schemes
                // so the response advertises exactly one metadata pointer.
                context.Response.Headers.Remove("WWW-Authenticate");
                context.Response.Headers["WWW-Authenticate"] = mcpChallenge;
            }

            return Task.CompletedTask;
        });
    }

    await next(context);
});

var localWebRoot = localMode ? builder.Configuration["Local:WebRoot"] : null;
var servesLocalSpa = !string.IsNullOrWhiteSpace(localWebRoot);
app.Use(async (context, next) =>
{
    var spaRequest = servesLocalSpa &&
                     !context.Request.Path.StartsWithSegments("/api") &&
                     !context.Request.Path.StartsWithSegments("/auth") &&
                     !context.Request.Path.StartsWithSegments("/mcp") &&
                     !context.Request.Path.StartsWithSegments("/health");
    SecurityHeaders.Apply(context.Response, spaRequest);
    await next(context);
});

app.Use(async (context, next) =>
{
    var incoming = context.Request.Headers["X-Correlation-ID"].ToString();
    var correlationId = incoming is { Length: > 0 and <= 64 } &&
                        incoming.All(character => char.IsLetterOrDigit(character) || character is '-' or '_')
        ? incoming
        : context.TraceIdentifier;

    context.TraceIdentifier = correlationId;
    context.Response.Headers["X-Correlation-ID"] = correlationId;
    Activity.Current?.SetTag("correlation_id", correlationId);
    using (app.Logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlationId }))
        await next(context);
});

app.UseExceptionHandler();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.OnStarting(() =>
        {
            context.Response.Headers["Cache-Control"] = "no-store";
            return Task.CompletedTask;
        });
    }

    await next(context);
});
app.UseWebSockets();
app.UseAuthentication();
app.UseRateLimiter();
app.UseMiddleware<CsrfMiddleware>();
app.UseAuthorization();

if (!servesLocalSpa)
{
    app.MapGet("/", () => Results.Ok(new
    {
        name = "InfraOrgIT API",
        status = "ok",
        version = Environment.GetEnvironmentVariable("APP_VERSION") ?? "dev"
    })).AllowAnonymous();
}
if (app.Environment.IsDevelopment())
    app.MapOpenApi();

if (mcpOidcConfigured)
{
    var frontendBase = builder.Configuration["Frontend:BaseUrl"]?.TrimEnd('/') ?? "";
    var resource = builder.Configuration["Mcp:PublicUrl"]?.TrimEnd('/') ?? $"{frontendBase}/mcp";
    var authorizationServer = mcpOidcAuthority;
    var metadata = () => Results.Ok(new
    {
        resource,
        authorization_servers = new[] { authorizationServer },
        scopes_supported = new[] { "mcp:read", "mcp:operate" },
        bearer_methods_supported = new[] { "header" }
    });
    app.MapGet("/.well-known/oauth-protected-resource", metadata).AllowAnonymous();
    app.MapGet("/mcp/.well-known/oauth-protected-resource", metadata).AllowAnonymous();
}
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = Program.WriteHealth
}).AllowAnonymous();

AuthEndpoints.Map(app);
if (localMode)
    LocalAuthEndpoints.Map(app);
SessionEndpoints.Map(app);
MenuEndpoints.Map(app);
ServerAccessEndpoints.Map(app);
ProvidersEndpoints.Map(app);
EnvironmentDefinitionsEndpoints.Map(app);
ProviderEnvironmentsEndpoints.Map(app);
ServersEndpoints.Map(app);
HaproxyEndpoints.Map(app);
MonitoringEndpoints.Map(app);
CertificateEndpoints.Map(app);
ServerUpdatePolicyEndpoints.Map(app);
TunnelServiceEndpoints.Map(app);
ServerApplicationsEndpoints.Map(app);
ServerApplicationDependenciesEndpoints.Map(app);
ApplicationsEndpoints.Map(app);
ApplicationTypesEndpoints.Map(app);
ApplicationEnvironmentsEndpoints.Map(app);
ApplicationApiKeysEndpoints.Map(app);
ApplicationApiCallEndpoints.Map(app);
ApiCallsEndpoints.Map(app);
ApplicationVersionsEndpoints.Map(app);
ApplicationVersionApisEndpoints.Map(app);
ApplicationApiQueryParamsEndpoints.Map(app);
ProjectsEndpoints.Map(app);
TopologyEndpoints.Map(app);
DiagramEndpoints.Map(app);
ServerCredentialsEndpoints.Map(app);
CommandTemplateEndpoints.Map(app);
RemoteClientEndpoints.Map(app);
ApplicationActionsEndpoints.Map(app);
ServerActionsEndpoints.Map(app);
DatabaseQueryEndpoints.Map(app);
ReachabilityEndpoints.Map(app);
CommandExecutionEndpoints.Map(app);
AuditEventsEndpoints.Map(app);
ClientEventsEndpoints.Map(app);
DesktopDevicesEndpoints.Map(app);
DataTransferEndpoints.Map(app);
ConsoleEndpoints.Map(app);
FileTransferEndpoints.Map(app);
DesktopDownloadEndpoints.Map(app);
UsersEndpoints.Map(app);
GroupsEndpoints.Map(app);
RolesEndpoints.Map(app);
MenusAdminEndpoints.Map(app);
ConnectionPolicyEndpoints.Map(app);
ProviderEnvironmentGroupRolesEndpoints.Map(app);
ProxyEndpoints.Map(app);
ApiTokensEndpoints.Map(app);
TunnelEndpoints.Map(app);

McpGrantsEndpoints.Map(app);
McpAgentsEndpoints.Map(app);

static bool HasScope(ClaimsPrincipal user, params string[] allowed)
{
    var scopes = user.FindAll("scope")
        .SelectMany(claim => claim.Value.Split(
            ' ', StringSplitOptions.RemoveEmptyEntries));
    return allowed.Any(scope => scopes.Contains(scope, StringComparer.Ordinal));
}

if (builder.Configuration.GetValue("Mcp:Enabled", true))
    app.MapMcp("/mcp")
        .RequireAuthorization("Mcp")
        .RequireRateLimiting("mcp");

if (servesLocalSpa)
{
    var webRoot = Path.GetFullPath(localWebRoot!);
    var fileProvider = new PhysicalFileProvider(webRoot);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = fileProvider });
    app.MapFallbackToFile("index.html", new StaticFileOptions
    {
        FileProvider = fileProvider,
    });
}

app.Run();

public partial class Program
{
    private static RateLimitPartition<string> Partition(string key, int permitLimit) =>
        RateLimitPartition.GetFixedWindowLimiter(
            key,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitLimit,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });

    private static string ClientKey(HttpContext context) =>
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private static string UserKey(HttpContext context) =>
        context.User.Identity?.Name ?? ClientKey(context);

    // Token callers get one budget per token; cookie/JWT callers per username.
    private static string ActorKey(HttpContext context) =>
        context.User.FindFirst("api_token_id")?.Value is { Length: > 0 } tokenId
            ? $"token:{tokenId}"
            : UserKey(context);

    private static Task WriteHealth(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsJsonAsync(new
        {
            status = report.Status.ToString(),
            checks = report.Entries.Select(entry => new
            {
                name = entry.Key,
                status = entry.Value.Status.ToString()
            })
        });
    }

    private static bool IsCredentialKey(string value)
    {
        try
        {
            return Convert.FromBase64String(value).Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool IsHttpsUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps;
}
