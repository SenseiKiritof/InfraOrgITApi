using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using InfraOrgIt.Api.BuildingBlocks.Authorization;
using InfraOrgIt.Api.BuildingBlocks.Audit;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.BuildingBlocks.Validation;
using InfraOrgIt.Api.Infrastructure.Files;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// Certificate inventory API: overview, list, detail, manual import, adoption
/// of a discovered certificate and a PEM download. Reads are open to every
/// signed-in client (D7); mutations stay with SystemAdmin. Private keys are
/// never accepted nor returned.
/// </summary>
public static class CertificateEndpoints
{
    private const long MaxPemBytes = 64 * 1024;
    private const long MaxImportBytes = 128 * 1024;
    private const int MaxImportFiles = 2;

    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/certificates").RequireAuthorization();

        group.MapGet("/overview", OverviewAsync);
        group.MapGet("", ListAsync);
        group.MapGet("/acme/orders", AcmeListAsync);
        group.MapPost("/acme/orders", AcmeCreateAsync).RequireRateLimiting("certificates");
        group.MapPost("/acme/orders/{id:int}/validate", AcmeValidateAsync)
            .RequireRateLimiting("certificates");
        group.MapPost("/acme/orders/{id:int}/cancel", AcmeCancelAsync)
            .RequireRateLimiting("certificates");
        group.MapGet("/{id:int}", DetailAsync);
        group.MapPost("/inspect", InspectAsync).RequireRateLimiting("certificates");
        group.MapPost("/import", ImportAsync).RequireRateLimiting("certificates");
        group.MapPost("/generate", GenerateAsync).RequireRateLimiting("certificates");
        group.MapPost("/refresh", RefreshAsync).RequireRateLimiting("certificates");
        group.MapPost("/targets/{id:int}/adopt", AdoptAsync).RequireRateLimiting("certificates");
        group.MapGet("/{id:int}/download", DownloadAsync);
        group.MapPost("/{id:int}/private-key/export-token", ExportTokenAsync)
            .RequireRateLimiting("certificates");
        group.MapPost("/{id:int}/private-key/export", ExportPrivateKeyAsync)
            .RequireRateLimiting("certificates");
        group.MapPost("/{id:int}/deployments", CreateDeploymentAsync)
            .RequireRateLimiting("certificates");
        group.MapPost("/{id:int}/deployments/{deploymentId:int}/deploy", DeployAsync)
            .RequireRateLimiting("certificates");
        group.MapDelete("/{id:int}/deployments/{deploymentId:int}", DeleteDeploymentAsync)
            .Produces(StatusCodes.Status204NoContent)
            .RequireRateLimiting("certificates");
        group.MapDelete("/{id:int}", DeleteCertificateAsync)
            .Produces(StatusCodes.Status204NoContent)
            .RequireRateLimiting("certificates");
    }

    private static async Task<IResult> OverviewAsync(
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var rows = await db.CertificateTargets.AsNoTracking()
            .Where(x => x.IsActive)
            .Select(x => new
            {
                x.Id,
                x.Host,
                x.Port,
                Environment = x.EnvironmentLabel,
                x.Source,
                x.MatchStatus,
                x.CheckStatus,
                x.CertificateId,
                x.ServedCertificateId,
                x.ServedNotAfter,
                x.LastCheckedAt,
                x.LastError,
                x.HaproxyInstanceId,
                Expected = x.Certificate == null ? null : new CertificateLink(
                    x.Certificate.Subject, x.Certificate.Issuer,
                    x.Certificate.NotBefore, x.Certificate.NotAfter,
                    x.Certificate.Thumbprint,
                    x.Certificate.SubjectAlternativeNames),
                Served = x.ServedCertificate == null ? null : new CertificateLink(
                    x.ServedCertificate.Subject, x.ServedCertificate.Issuer,
                    x.ServedCertificate.NotBefore, x.ServedCertificate.NotAfter,
                    x.ServedCertificate.Thumbprint,
                    x.ServedCertificate.SubjectAlternativeNames)
            })
            .ToListAsync(ct);

        var targets = rows
            .Select(x => new CertificateTargetDto(
                x.Id, x.Host, x.Port, x.Environment, x.Source,
                x.MatchStatus, x.CheckStatus, x.CertificateId,
                x.ServedCertificateId,
                (x.Expected ?? x.Served)?.Subject,
                (x.Expected ?? x.Served)?.Issuer,
                (x.Expected ?? x.Served)?.NotBefore,
                (x.Expected ?? x.Served)?.NotAfter,
                x.ServedNotAfter,
                DaysRemaining(x.Expected ?? x.Served, now),
                (x.Expected ?? x.Served)?.Thumbprint,
                (x.Expected ?? x.Served)?.Sans,
                x.LastCheckedAt,
                x.LastError,
                x.HaproxyInstanceId))
            .OrderBy(x => Severity(x.CheckStatus))
            .ThenBy(x => x.Host, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var totals = new CertificateTotalsDto(
            Targets: targets.Count,
            Ok: targets.Count(x => x.CheckStatus == "Ok"),
            Expiring: targets.Count(x => x.CheckStatus == "Expiring"),
            Expired: targets.Count(x => x.CheckStatus == "Expired"),
            Untrusted: targets.Count(x => x.CheckStatus == "Untrusted"),
            HostnameMismatch: targets.Count(x => x.CheckStatus == "HostnameMismatch"),
            Unreachable: targets.Count(x => x.CheckStatus == "Unreachable"),
            NoCertificate: targets.Count(x => x.CheckStatus == "NoCertificate"),
            Unknown: targets.Count(x => x.CheckStatus == "Unknown"),
            Managed: targets.Count(x => x.MatchStatus == "Managed"),
            Unmanaged: targets.Count(x => x.MatchStatus is "Unmanaged" or "Unknown"),
            Mismatch: targets.Count(x => x.MatchStatus == "Mismatch"),
            Expiring7: ExpiringWithin(targets, now, CertificateExpiry.CriticalDays),
            Expiring30: ExpiringWithin(targets, now, CertificateExpiry.WarningDays));

        var capturedAtUtc = rows
            .Select(x => x.LastCheckedAt)
            .Where(x => x is not null)
            .Max();

        return Results.Ok(new CertificateOverviewDto(capturedAtUtc, totals, targets));
    }

    private static async Task<IResult> ListAsync(
        HttpContext http,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var search = http.Request.Query["search"].ToString().Trim();
        var source = http.Request.Query["source"].ToString().Trim();
        var status = http.Request.Query["status"].ToString().Trim();

        var query = db.Certificates.AsNoTracking();
        if (search.Length > 0)
        {
            var term = search.ToLowerInvariant();
            query = query.Where(x =>
                x.Name.ToLower().Contains(term) ||
                x.Subject.ToLower().Contains(term) ||
                x.Issuer.ToLower().Contains(term) ||
                x.SubjectAlternativeNames.ToLower().Contains(term));
        }

        if (source.Length > 0)
            query = query.Where(x => x.Source == source);
        if (status.Length > 0)
            query = query.Where(x => x.Status == status);

        var items = await query
            .OrderBy(x => x.NotAfter == null ? 1 : 0)
            .ThenBy(x => x.NotAfter)
            .ThenBy(x => x.Name)
            .Select(x => new CertificateSummaryDto(
                x.Id,
                x.Name,
                x.Source,
                x.Status,
                x.Subject,
                x.Issuer,
                x.NotBefore,
                x.NotAfter,
                x.SubjectAlternativeNames,
                x.HasPrivateKey,
                x.Owner,
                x.AutoRenew,
                x.RenewalDays,
                x.EnvironmentLabel,
                db.CertificateTargets.Count(t => t.CertificateId == x.Id),
                x.UpdatedAt))
            .ToListAsync(ct);

        return Results.Ok(items);
    }

    private static async Task<IResult> AcmeListAsync(
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        HttpContext http,
        AcmeOrderService service,
        CancellationToken ct)
    {
        await access.RequireSystemAdminAsync(user, ct);
        var status = http.Request.Query["status"].ToString().Trim();
        var orders = await service.ListAsync(status, ct);
        return Results.Ok(orders);
    }

    private static async Task<IResult> AcmeCreateAsync(
        AcmeOrderInput input,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        AcmeOrderService service,
        CancellationToken ct)
    {
        await access.RequireSystemAdminAsync(user, ct);
        var order = await service.CreateAsync(input, user, ct);
        return Results.Ok(order);
    }

    private static async Task<IResult> AcmeValidateAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        AcmeOrderService service,
        CancellationToken ct)
    {
        await access.RequireSystemAdminAsync(user, ct);
        var order = await service.ValidateAsync(id, user, ct);
        return Results.Ok(order);
    }

    private static async Task<IResult> AcmeCancelAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        AcmeOrderService service,
        CancellationToken ct)
    {
        await access.RequireSystemAdminAsync(user, ct);
        var order = await service.CancelAsync(id, user, ct);
        return Results.Ok(order);
    }

    private static async Task<IResult> DetailAsync(
        int id,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var detail = await BuildDetailAsync(db, id, ct);
        return detail is null ? throw Guard.NotFound("Certificato", id) : Results.Ok(detail);
    }

    private static async Task<IResult> InspectAsync(
        HttpRequest request,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        CancellationToken ct)
    {
        await access.RequireSystemAdminAsync(user, ct);

        if (!request.HasFormContentType)
            throw new ApiException(StatusCodes.Status400BadRequest, "bad_request",
                "La richiesta deve essere multipart/form-data.");

        if (request.ContentLength is > MaxImportBytes)
            throw Guard.Unprocessable(
                $"L'import supera il limite di {MaxImportBytes} byte.");

        var form = await request.ReadFormAsync(ct);

        if (form.Files.Count > MaxImportFiles)
            throw Guard.Unprocessable(
                $"Un import può contenere al massimo {MaxImportFiles} file.");
        if (form.Files.Sum(x => x.Length) > MaxImportBytes)
            throw Guard.Unprocessable(
                $"L'import supera il limite di {MaxImportBytes} byte.");
        var textBytes = Encoding.UTF8.GetByteCount(form["pem"].ToString()) +
                        Encoding.UTF8.GetByteCount(form["privateKey"].ToString());
        if (textBytes > MaxImportBytes)
            throw Guard.Unprocessable(
                $"L'import supera il limite di {MaxImportBytes} byte.");

        var certificateParts = new List<string>();
        var keyParts = new List<string>();
        foreach (var file in form.Files)
        {
            var content = await ReadUploadAsync(file, ct);
            if (IsKeyField(file.Name))
                keyParts.Add(content);
            else
                certificateParts.Add(content);
        }

        var pemField = form["pem"].ToString();
        if (!string.IsNullOrWhiteSpace(pemField)) certificateParts.Add(pemField);
        var keyField = form["privateKey"].ToString();
        if (!string.IsNullOrWhiteSpace(keyField)) keyParts.Add(keyField);

        var allPem = string.Join('\n', certificateParts.Concat(keyParts));
        if (string.IsNullOrWhiteSpace(allPem) ||
            CertificateProbe.ExtractPemBlocks(allPem).Count == 0)
            throw Guard.Unprocessable("Il PEM non contiene un certificato.");

        var certificates = CertificateProbe.ParsePem(allPem);
        if (certificates.Count == 0)
            throw Guard.Unprocessable("Il PEM non è un certificato leggibile.");

        var leaf = certificates[0];

        var keyPem = keyParts
            .Select(CertificateKeyMaterial.ExtractPrivateKeyPem)
            .FirstOrDefault(x => x is not null)
            ?? CertificateKeyMaterial.ExtractPrivateKeyPem(allPem);

        var hasPrivateKey = keyPem is not null;
        var privateKeyMatches = false;
        string? privateKeyError = null;
        if (keyPem is not null)
        {
            if (CertificateKeyMaterial.TryCreateWithKey(
                    CertificateKeyMaterial.PublicPem(certificates), keyPem,
                    out var withKey, out var keyError))
            {
                privateKeyMatches = true;
                withKey?.Dispose();
            }
            else
            {
                privateKeyError = keyError ?? "Chiave privata non valida.";
            }
        }

        var sanExtension = leaf.Extensions
            .OfType<X509SubjectAlternativeNameExtension>()
            .FirstOrDefault();
        var suggestedHost = sanExtension?.EnumerateDnsNames()
            .Select(CertificateProbe.NormalizeHost)
            .FirstOrDefault(x => x is not null)
            ?? CertificateProbe.NormalizeHost(CertificateName(leaf));

        var suggestedName = CertificateNames.Sanitized(CertificateName(leaf))
            ?? CertificateNames.Sanitized(suggestedHost)
            ?? "Certificato";

        return Results.Ok(new CertificateInspectionDto(
            CertificateProbe.Clip(leaf.Subject, 500) ?? "",
            CertificateProbe.Clip(leaf.Issuer, 500) ?? "",
            CertificateProbe.Clip(leaf.SerialNumber, 100) ?? "",
            CertificateProbe.ThumbprintOf(leaf),
            leaf.NotBefore.ToUniversalTime(),
            leaf.NotAfter.ToUniversalTime(),
            CertificateProbe.Clip(CertificateProbe.DnsNames(leaf), 1000) ?? "",
            CertificateProbe.KeyAlgorithmOf(leaf),
            suggestedName,
            suggestedHost,
            hasPrivateKey,
            privateKeyMatches,
            privateKeyError));
    }

    private static async Task<IResult> ImportAsync(
        HttpRequest request,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        IOptions<CertificateOptions> options,
        CertificateKeyCipher cipher,
        CancellationToken ct)
    {
        await access.RequireSystemAdminAsync(user, ct);

        if (!request.HasFormContentType)
            throw new ApiException(StatusCodes.Status400BadRequest, "bad_request",
                "La richiesta deve essere multipart/form-data.");

        if (request.ContentLength is > MaxImportBytes)
            throw Guard.Unprocessable(
                $"L'import supera il limite di {MaxImportBytes} byte.");

        var form = await request.ReadFormAsync(ct);

        if (form.Files.Count > MaxImportFiles)
            throw Guard.Unprocessable(
                $"Un import può contenere al massimo {MaxImportFiles} file.");
        if (form.Files.Sum(x => x.Length) > MaxImportBytes)
            throw Guard.Unprocessable(
                $"L'import supera il limite di {MaxImportBytes} byte.");
        var textBytes = Encoding.UTF8.GetByteCount(form["pem"].ToString()) +
                        Encoding.UTF8.GetByteCount(form["privateKey"].ToString());
        if (textBytes > MaxImportBytes)
            throw Guard.Unprocessable(
                $"L'import supera il limite di {MaxImportBytes} byte.");

        var certificateParts = new List<string>();
        var keyParts = new List<string>();
        foreach (var file in form.Files)
        {
            var content = await ReadUploadAsync(file, ct);
            if (IsKeyField(file.Name))
                keyParts.Add(content);
            else
                certificateParts.Add(content);
        }

        var pemField = form["pem"].ToString();
        if (!string.IsNullOrWhiteSpace(pemField)) certificateParts.Add(pemField);
        var keyField = form["privateKey"].ToString();
        if (!string.IsNullOrWhiteSpace(keyField)) keyParts.Add(keyField);

        var allPem = string.Join('\n', certificateParts.Concat(keyParts));
        if (string.IsNullOrWhiteSpace(allPem) ||
            CertificateProbe.ExtractPemBlocks(allPem).Count == 0)
            throw Guard.Unprocessable("Il PEM non contiene un certificato.");

        var certificates = CertificateProbe.ParsePem(allPem);
        if (certificates.Count == 0)
            throw Guard.Unprocessable("Il PEM non è un certificato leggibile.");

        var keyPem = keyParts
            .Select(CertificateKeyMaterial.ExtractPrivateKeyPem)
            .FirstOrDefault(x => x is not null)
            ?? CertificateKeyMaterial.ExtractPrivateKeyPem(allPem);

        string? storedKeyPem = null;
        if (keyPem is not null)
        {
            if (!cipher.CanEncrypt)
                throw Guard.Unprocessable(
                    "Configurare Certificates:KeyEncryptionKeys per conservare la chiave privata.");
            if (!CertificateKeyMaterial.TryCreateWithKey(
                    CertificateKeyMaterial.PublicPem(certificates), keyPem,
                    out var withKey, out var keyError))
                throw Guard.Unprocessable(keyError ?? "Chiave privata non valida.");
            try
            {
                storedKeyPem = CertificateKeyMaterial.ExportPrivateKeyPem(withKey!);
            }
            finally
            {
                withKey?.Dispose();
            }
        }

        var hasKey = storedKeyPem is not null;
        var leaf = certificates[0];
        var thumbprint = CertificateProbe.ThumbprintOf(leaf);
        var now = DateTime.UtcNow;
        var warningDays = options.Value.ExpiryWarningDays;

        var name = CertificateNames.Optional(form["name"].ToString());
        var host = CertificateProbe.NormalizeHost(form["host"].ToString());
        var port = int.TryParse(form["port"].ToString(), out var parsedPort)
            ? Guard.Port(parsedPort, "port")
            : 443;
        var environment = Guard.OptionalText(
            form["environment"].ToString(), "environment", 200);
        var owner = Guard.OptionalText(form["owner"].ToString(), "owner", 200);
        var notes = Guard.OptionalText(form["notes"].ToString(), "notes", 1000);
        var autoRenew = ParseBool(form["autoRenew"].ToString());
        var renewalDays = ParseInt(form["renewalDays"].ToString());

        var certificate = await db.Certificates
            .FirstOrDefaultAsync(x => x.Thumbprint == thumbprint, ct);

        if (certificate is null)
        {
            certificate = new Certificate
            {
                Name = name ?? CertificateNames.Sanitized(CertificateName(leaf)) ?? host ?? "Certificato",
                Source = "Imported",
                Status = CertificateProbe.CertificateStatus(
                    leaf.NotAfter.ToUniversalTime(), now, warningDays),
                Subject = CertificateProbe.Clip(leaf.Subject, 500) ?? "",
                Issuer = CertificateProbe.Clip(leaf.Issuer, 500) ?? "",
                SerialNumber = CertificateProbe.Clip(leaf.SerialNumber, 100) ?? "",
                Thumbprint = thumbprint,
                NotBefore = leaf.NotBefore.ToUniversalTime(),
                NotAfter = leaf.NotAfter.ToUniversalTime(),
                SubjectAlternativeNames =
                    CertificateProbe.Clip(CertificateProbe.DnsNames(leaf), 1000) ?? "",
                KeyAlgorithm = CertificateProbe.KeyAlgorithmOf(leaf),
                HasPrivateKey = hasKey,
                EnvironmentLabel = environment,
                RenewalDays = renewalDays ?? 30
            };
            if (owner is not null) certificate.Owner = owner;
            if (notes is not null) certificate.Notes = notes;
            if (autoRenew is not null) certificate.AutoRenew = autoRenew.Value;
            db.Certificates.Add(certificate);
            await db.SaveChangesAsync(ct);
        }
        else
        {
            if (certificate.Source == "Discovered")
                certificate.Source = "Imported";
            if (owner is not null) certificate.Owner = owner;
            if (notes is not null) certificate.Notes = notes;
            if (autoRenew is not null) certificate.AutoRenew = autoRenew.Value;
            if (renewalDays is not null) certificate.RenewalDays = renewalDays.Value;
            if (hasKey) certificate.HasPrivateKey = true;
            await db.SaveChangesAsync(ct);
        }

        var version = await db.CertificateVersions
            .FirstOrDefaultAsync(x => x.CertificateId == certificate.Id &&
                                      x.Thumbprint == thumbprint, ct);
        if (version is null)
        {
            version = new CertificateVersion
            {
                CertificateId = certificate.Id,
                Pem = CertificateKeyMaterial.PublicPem(certificates),
                Thumbprint = thumbprint,
                NotBefore = leaf.NotBefore.ToUniversalTime(),
                NotAfter = leaf.NotAfter.ToUniversalTime(),
                Issuer = CertificateProbe.Clip(leaf.Issuer, 500) ?? "",
                Subject = CertificateProbe.Clip(leaf.Subject, 500) ?? "",
                Source = certificate.Source
            };
            db.CertificateVersions.Add(version);
            await db.SaveChangesAsync(ct);
        }

        if (hasKey)
        {
            var (ciphertext, keyVersion) =
                cipher.Encrypt(storedKeyPem!);
            var stored = await db.CertificateKeys.FirstOrDefaultAsync(
                x => x.CertificateVersionId == version.Id && x.Purpose == "Deploy", ct);
            if (stored is null)
            {
                stored = new CertificateKey
                {
                    CertificateId = certificate.Id,
                    CertificateVersionId = version.Id,
                    Purpose = "Deploy"
                };
                db.CertificateKeys.Add(stored);
            }

            stored.Ciphertext = ciphertext;
            stored.KeyVersion = keyVersion;
            stored.RetainUntil = now.AddDays(Math.Max(options.Value.KeyRetentionDays, 1));
            stored.CreatedBy = user.Identity?.Name;
            await db.SaveChangesAsync(ct);
        }

        if (host is not null)
        {
            var target = await db.CertificateTargets
                .FirstOrDefaultAsync(x => x.Host == host && x.Port == port, ct);
            if (target is null)
            {
                target = new CertificateTarget
                {
                    Host = host,
                    Port = port,
                    Source = "Manual",
                    EnvironmentLabel = environment
                };
                db.CertificateTargets.Add(target);
            }

            target.CertificateId = certificate.Id;
            target.MatchStatus = MatchStatusFor(target);
            await db.SaveChangesAsync(ct);
        }
        else
        {
            var names = CertificateProbe.DnsNames(leaf)?
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(CertificateProbe.NormalizeHost)
                .OfType<string>()
                .ToList() ?? [];
            List<CertificateTarget> targets = names.Count == 0
                ? []
                : await db.CertificateTargets
                    .Where(x => x.IsActive && names.Contains(x.Host))
                    .ToListAsync(ct);
            if (targets.Count == 0 && names.Count > 0)
            {
                var created = new CertificateTarget
                {
                    Host = names[0],
                    Port = 443,
                    Source = "Manual",
                    EnvironmentLabel = environment
                };
                db.CertificateTargets.Add(created);
                targets = [created];
            }

            foreach (var target in targets)
            {
                target.CertificateId = certificate.Id;
                target.MatchStatus = MatchStatusFor(target);
            }

            await db.SaveChangesAsync(ct);
        }

        var detail = await BuildDetailAsync(db, certificate.Id, ct);
        return Results.Ok(detail);
    }

    private static async Task<IResult> GenerateAsync(
        CertificateGenerateInput input,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        IOptions<CertificateOptions> options,
        CertificateKeyCipher cipher,
        IAuditService audit,
        CancellationToken ct)
    {
        await access.RequireSystemAdminAsync(user, ct);

        if (!cipher.CanEncrypt)
            throw Guard.Unprocessable(
                "Configurare Certificates:KeyEncryptionKeys per generare un certificato con chiave privata.");

        var commonName = Guard.Text(input.CommonName, "commonName", 200);
        var sans = input.Sans ?? [];
        if (sans.Count > 100)
            throw Guard.Unprocessable("Il numero di SAN supera 100.");
        var keyAlgorithm = input.KeyAlgorithm?.Trim().ToUpperInvariant() ?? "";
        if (keyAlgorithm is not ("RSA" or "ECDSA"))
            throw Guard.Unprocessable(
                "Il campo keyAlgorithm deve essere RSA o ECDSA.");
        if (keyAlgorithm == "RSA" && input.KeySize is not (2048 or 3072 or 4096))
            throw Guard.Unprocessable(
                "Per RSA il campo keySize deve essere 2048, 3072 o 4096.");
        if (keyAlgorithm == "ECDSA" && input.KeySize is not (256 or 384))
            throw Guard.Unprocessable(
                "Per ECDSA il campo keySize deve essere 256 o 384.");
        if (input.ValidityDays is < 1 or > 3650)
            throw Guard.Unprocessable(
                "Il campo validityDays deve essere tra 1 e 3650.");
        var port = input.Port is int value ? Guard.Port(value, "port") : 443;

        var name = CertificateNames.Optional(input.Name);
        var environment = Guard.OptionalText(input.Environment, "environment", 200);
        var owner = Guard.OptionalText(input.Owner, "owner", 200);
        var notes = Guard.OptionalText(input.Notes, "notes", 1000);
        var host = input.Host is null
            ? null
            : CertificateProbe.NormalizeHost(input.Host)
              ?? throw Guard.Unprocessable("Il campo host non è valido.");

        GeneratedCertificate generated;
        try
        {
            generated = CertificateFactory.Generate(
                commonName, sans, keyAlgorithm,
                input.KeySize, input.ValidityDays);
        }
        catch (ArgumentException exception)
        {
            throw Guard.Unprocessable(exception.Message);
        }

        var now = DateTime.UtcNow;
        var publicPem = generated.PublicPem;
        var privateKeyPem = generated.PrivateKeyPem;
        var thumbprint = generated.Thumbprint;
        var leafSubject = generated.Subject;
        var leafIssuer = generated.Issuer;
        var leafSerial = generated.SerialNumber;
        var leafSans = generated.SubjectAlternativeNames;
        var leafAlgorithm = generated.KeyAlgorithm;
        var notBefore = generated.NotBefore;
        var notAfter = generated.NotAfter;
        generated.Certificate.Dispose();

        var certificate = new Certificate
        {
            Name = name ?? CertificateNames.Sanitized(commonName) ?? "Certificato",
            Source = "Generated",
            Status = CertificateProbe.CertificateStatus(
                notAfter, now, options.Value.ExpiryWarningDays),
            Subject = leafSubject,
            Issuer = leafIssuer,
            SerialNumber = leafSerial,
            Thumbprint = thumbprint,
            NotBefore = notBefore,
            NotAfter = notAfter,
            SubjectAlternativeNames = leafSans,
            KeyAlgorithm = leafAlgorithm,
            HasPrivateKey = true,
            EnvironmentLabel = environment,
            RenewalDays = input.RenewalDays ?? 30
        };
        if (owner is not null) certificate.Owner = owner;
        if (notes is not null) certificate.Notes = notes;
        certificate.AutoRenew = input.AutoRenew;
        db.Certificates.Add(certificate);
        await db.SaveChangesAsync(ct);

        var version = new CertificateVersion
        {
            CertificateId = certificate.Id,
            Pem = publicPem,
            Thumbprint = thumbprint,
            NotBefore = notBefore,
            NotAfter = notAfter,
            Issuer = leafIssuer,
            Subject = leafSubject,
            Source = "Generated"
        };
        db.CertificateVersions.Add(version);
        await db.SaveChangesAsync(ct);

        var (ciphertext, keyVersion) = cipher.Encrypt(privateKeyPem);
        db.CertificateKeys.Add(new CertificateKey
        {
            CertificateId = certificate.Id,
            CertificateVersionId = version.Id,
            Ciphertext = ciphertext,
            KeyVersion = keyVersion,
            Purpose = "Deploy",
            RetainUntil = now.AddDays(Math.Max(options.Value.KeyRetentionDays, 1)),
            CreatedBy = user.Identity?.Name
        });
        await db.SaveChangesAsync(ct);

        if (host is not null)
        {
            var target = await db.CertificateTargets
                .FirstOrDefaultAsync(x => x.Host == host && x.Port == port, ct);
            if (target is null)
            {
                target = new CertificateTarget
                {
                    Host = host,
                    Port = port,
                    Source = "Manual",
                    EnvironmentLabel = environment
                };
                db.CertificateTargets.Add(target);
            }

            target.CertificateId = certificate.Id;
            target.MatchStatus = "Unknown";
            await db.SaveChangesAsync(ct);
        }

        await audit.RecordAsync(
            AuditEntries.Change(user, "certificate.generate", "Certificate",
                certificate.Id,
                detail: new
                {
                    thumbprint,
                    commonName,
                    source = "Generated"
                }),
            ct);

        var detail = await BuildDetailAsync(db, certificate.Id, ct);
        return Results.Ok(detail);
    }

    private static async Task<IResult> AdoptAsync(
        int id,
        CertificateAdoptInput input,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        await access.RequireSystemAdminAsync(user, ct);

        var target = await db.CertificateTargets
            .FirstOrDefaultAsync(x => x.Id == id && x.IsActive, ct)
            ?? throw Guard.NotFound("Target", id);
        var certificateId = target.ServedCertificateId
            ?? throw Guard.Unprocessable(
                "Il target non ha un certificato osservato da adottare.");

        var certificate = await db.Certificates
            .FirstOrDefaultAsync(x => x.Id == certificateId, ct)
            ?? throw Guard.Unprocessable(
                "Il certificato osservato non è più disponibile.");

        if (certificate.Source == "Discovered")
            certificate.Source = "Imported";
        if (input.Owner is not null)
            certificate.Owner = Guard.OptionalText(input.Owner, "owner", 200);
        if (input.Notes is not null)
            certificate.Notes = Guard.OptionalText(input.Notes, "notes", 1000);
        if (input.AutoRenew is not null)
            certificate.AutoRenew = input.AutoRenew.Value;
        if (input.RenewalDays is not null)
            certificate.RenewalDays = Guard.OptionalPositive(
                input.RenewalDays, "renewalDays") ?? certificate.RenewalDays;

        target.CertificateId = target.ServedCertificateId;
        target.MatchStatus = "Managed";
        await db.SaveChangesAsync(ct);

        var now = DateTime.UtcNow;
        return Results.Ok(TargetDto(
            target.Id, target.Host, target.Port, target.EnvironmentLabel,
            target.Source, target.MatchStatus, target.CheckStatus,
            target.CertificateId, target.ServedCertificateId,
            certificate, target.ServedNotAfter, target.LastCheckedAt,
            target.LastError, target.HaproxyInstanceId, now));
    }

    private static IResult RefreshAsync(CertificateRefreshRunner runner) =>
        Results.Json(
            new CertificateRefreshResult(runner.Start()),
            statusCode: StatusCodes.Status202Accepted);

    private static async Task<IResult> DownloadAsync(
        int id,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        var certificate = await db.Certificates.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Certificato", id);

        var versions = await db.CertificateVersions.AsNoTracking()
            .Where(x => x.CertificateId == id)
            .ToListAsync(ct);
        var version = versions
            .OrderBy(x => x.NotAfter is null ? 1 : 0)
            .ThenByDescending(x => x.NotAfter)
            .ThenByDescending(x => x.Id)
            .FirstOrDefault()
            ?? throw Guard.NotFound("Versione del certificato", id);

        return Results.File(
            Encoding.UTF8.GetBytes(version.Pem),
            "application/x-pem-file",
            $"{SafeFileName(certificate.Name)}.pem");
    }

    private static async Task<IResult> ExportTokenAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        IOptions<CertificateOptions> options,
        IAuditService audit,
        HttpContext http,
        CancellationToken ct)
    {
        await access.RequireSystemAdminAsync(user, ct);

        var certificate = await db.Certificates.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Certificato", id);

        var now = DateTime.UtcNow;
        var hasKey = await db.CertificateKeys.AsNoTracking()
            .AnyAsync(x => x.CertificateId == id &&
                           (x.RetainUntil == null || x.RetainUntil > now), ct);
        if (!hasKey)
            throw Guard.Unprocessable(
                "Nessuna chiave privata conservata per il certificato.");

        var token = ToBase64Url(RandomNumberGenerator.GetBytes(32));
        var expiresAt = now.AddSeconds(
            Math.Max(options.Value.KeyExportTokenSeconds, 1));

        db.CertificateKeyExportTokens.Add(new CertificateKeyExportToken
        {
            CertificateId = id,
            UserName = user.Identity?.Name ?? "",
            TokenHash = HashToken(token),
            ExpiresAt = expiresAt
        });
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(
            AuditEntries.Change(user, "certificate.key.export_token", "Certificate", id,
                detail: new
                {
                    thumbprint = certificate.Thumbprint,
                    expiresAtUtc = expiresAt
                }),
            ct);

        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new CertificateKeyExportTokenDto(token, expiresAt));
    }

    private static async Task<IResult> ExportPrivateKeyAsync(
        int id,
        CertificateKeyExportInput? input,
        HttpContext http,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        IAuditService audit,
        CertificateKeyCipher cipher,
        CancellationToken ct)
    {
        await access.RequireSystemAdminAsync(user, ct);

        var token = http.Request.Headers["X-Export-Token"].ToString().Trim();
        if (token.Length == 0)
            throw Guard.Forbidden("Token di export mancante.");
        var reason = Guard.OptionalText(input?.Reason, "reason", 500);

        var now = DateTime.UtcNow;
        var userName = user.Identity?.Name ?? "";
        var tokenHash = HashToken(token);
        var exportToken = await db.CertificateKeyExportTokens
            .FirstOrDefaultAsync(x => x.CertificateId == id &&
                                      x.TokenHash == tokenHash &&
                                      x.UserName == userName &&
                                      x.UsedAt == null &&
                                      x.ExpiresAt > now, ct)
            ?? throw Guard.Forbidden("Token di export non valido o scaduto.");

        exportToken.UsedAt = now;
        await db.SaveChangesAsync(ct);

        var certificate = await db.Certificates
            .FirstOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Certificato", id);

        var key = await db.CertificateKeys
            .Where(x => x.CertificateId == id &&
                        (x.RetainUntil == null || x.RetainUntil > now))
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.CertificateVersion!.NotAfter)
            .ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(ct)
            ?? throw Guard.Unprocessable(
                "Nessuna chiave privata conservata per il certificato.");

        var keyPem = cipher.Decrypt(key.Ciphertext, key.KeyVersion);
        key.LastAccessedAt = now;
        await db.SaveChangesAsync(ct);

        await audit.RecordAsync(
            AuditEntries.Change(user, "certificate.key.export", "Certificate", id,
                detail: new
                {
                    thumbprint = certificate.Thumbprint,
                    reason
                }),
            ct);

        http.Response.Headers.CacheControl = "no-store";
        return Results.File(
            Encoding.UTF8.GetBytes(keyPem),
            "application/x-pem-file",
            $"{SafeFileName(certificate.Name)}.key.pem");
    }

    private static async Task<IResult> CreateDeploymentAsync(
        int id,
        CertificateDeploymentInput input,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        IOptions<CertificateOptions> options,
        CancellationToken ct)
    {
        await access.RequireSystemAdminAsync(user, ct);

        var kind = input.Kind?.Trim() ?? "";
        if (kind is not ("HaproxyStorage" or "HaproxyPath" or "NginxPath"))
            throw Guard.Unprocessable(
                "Il campo kind deve essere HaproxyStorage, HaproxyPath o NginxPath.");

        var certificate = await db.Certificates
            .FirstOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Certificato", id);

        var roots = options.Value.AllowedDeploymentRoots;
        var configPath = kind == "HaproxyPath"
            ? Guard.OptionalText(input.ConfigPath, "configPath", 500)
            : null;
        if (configPath is not null)
            configPath = CertificateDeploymentPaths.EnsureAllowed(configPath, roots);

        var deployment = new CertificateDeployment
        {
            CertificateId = certificate.Id,
            Kind = kind,
            ConfigPath = configPath,
            Status = "Pending"
        };

        string target;
        if (kind == "NginxPath")
        {
            if (input.ServerId is not int serverId)
                throw Guard.Unprocessable(
                    "Il campo serverId è obbligatorio per NginxPath.");

            var server = await db.Servers.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == serverId, ct)
                ?? throw Guard.NotFound("Server", serverId);

            deployment.ServerId = server.Id;
            deployment.Path = CertificateDeploymentPaths.EnsureAllowed(
                DeployPath(input.Path, "path"), roots);
            deployment.KeyPath = CertificateDeploymentPaths.EnsureAllowed(
                DeployPath(input.KeyPath, "keyPath"), roots);
            target = server.Name;
        }
        else
        {
            if (input.HaproxyInstanceId is not int instanceId)
                throw Guard.Unprocessable(
                    $"Il campo haproxyInstanceId è obbligatorio per {kind}.");

            var instance = await db.HaproxyInstances.AsNoTracking()
                .Include(x => x.Server)
                .FirstOrDefaultAsync(x => x.Id == instanceId, ct)
                ?? throw Guard.NotFound("Istanza HAProxy", instanceId);

            deployment.HaproxyInstanceId = instance.Id;
            deployment.ServerId = instance.ServerId;
            target = instance.Name;

            if (kind == "HaproxyPath")
            {
                deployment.Path = CertificateDeploymentPaths.EnsureAllowed(
                    DeployPath(input.Path, "path"), roots);
            }
            else
            {
                deployment.StorageName = StorageName(input.StorageName)
                    ?? SafeFileName(certificate.Name);
            }
        }

        db.CertificateDeployments.Add(deployment);
        await db.SaveChangesAsync(ct);

        return Results.Ok(DeploymentDto(deployment, target));
    }

    /// <summary>
    /// Absolute remote path of a file deploy: bounded length, no traversal.
    /// </summary>
    public static string DeployPath(string? value, string field)
    {
        var raw = Guard.Text(value, field, 500);
        if (raw.Contains("..", StringComparison.Ordinal))
            throw Guard.Unprocessable(
                $"Il campo {field} non può contenere \"..\".");
        if (!raw.StartsWith('/'))
            throw Guard.Unprocessable(
                $"Il campo {field} deve essere un percorso assoluto.");
        return RemotePath.Normalize(raw);
    }

    private static async Task<IResult> DeployAsync(
        int id,
        int deploymentId,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        ICertificateDeploymentExecutor executor,
        CancellationToken ct)
    {
        var deployment = await db.CertificateDeployments
            .Include(x => x.HaproxyInstance).ThenInclude(x => x!.Server)
            .Include(x => x.Server)
            .FirstOrDefaultAsync(x => x.Id == deploymentId && x.CertificateId == id, ct)
            ?? throw Guard.NotFound("Deploy del certificato", deploymentId);

        var instance = deployment.HaproxyInstance;
        var server = instance?.Server ?? deployment.Server
            ?? throw Guard.Unprocessable(
                "Il server di destinazione del deploy non è più disponibile.");

        await access.RequireAdminAsync(
            user, [server.ProviderEnvironmentId], ct);

        var targetEnvironments = await db.CertificateTargets.AsNoTracking()
            .Where(x => x.CertificateId == id && x.ProviderEnvironmentId != null)
            .Select(x => x.ProviderEnvironmentId!.Value)
            .Distinct()
            .ToListAsync(ct);
        if (targetEnvironments.Count > 0 &&
            !targetEnvironments.Contains(server.ProviderEnvironmentId))
            throw Guard.Forbidden(
                "Il certificato è associato a un altro ambiente.");

        var executed = await executor.ExecuteAsync(deployment, user, ct);
        return Results.Ok(DeploymentDto(executed,
            instance?.Name ?? deployment.Server?.Name));
    }

    private static async Task<IResult> DeleteCertificateAsync(
        int id,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        IAuditService audit,
        CancellationToken ct)
    {
        await access.RequireSystemAdminAsync(user, ct);

        var certificate = await db.Certificates
            .FirstOrDefaultAsync(x => x.Id == id, ct)
            ?? throw Guard.NotFound("Certificato", id);

        // Manual targets are created together with the certificate and have no
        // inventory value on their own; discovered targets stay and are unlinked.
        var manualTargets = await db.CertificateTargets
            .Where(x => x.CertificateId == id && x.Source == "Manual")
            .ToListAsync(ct);

        await audit.RecordAsync(
            AuditEntries.Change(user, "certificate.delete", "Certificate", id,
                detail: new
                {
                    thumbprint = certificate.Thumbprint,
                    name = certificate.Name,
                    source = certificate.Source
                }),
            ct);

        db.CertificateTargets.RemoveRange(manualTargets);
        db.Certificates.Remove(certificate);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteDeploymentAsync(
        int id,
        int deploymentId,
        ClaimsPrincipal user,
        EnvironmentAccessService access,
        InfraOrgItDbContext db,
        CancellationToken ct)
    {
        await access.RequireSystemAdminAsync(user, ct);

        var deployment = await db.CertificateDeployments
            .FirstOrDefaultAsync(x => x.Id == deploymentId && x.CertificateId == id, ct)
            ?? throw Guard.NotFound("Deploy del certificato", deploymentId);

        db.CertificateDeployments.Remove(deployment);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static CertificateDeploymentDto DeploymentDto(
        CertificateDeployment deployment,
        string? target) =>
        new(deployment.Id, deployment.Kind, deployment.HaproxyInstanceId,
            deployment.ServerId, target, deployment.Path, deployment.KeyPath,
            deployment.StorageName, deployment.Status, deployment.LastError,
            deployment.LastDeployedAt, deployment.LastDeployedBy);

    private static async Task<CertificateDetailDto?> BuildDetailAsync(
        InfraOrgItDbContext db,
        int id,
        CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var certificate = await db.Certificates.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, ct);
        if (certificate is null) return null;

        var targets = await db.CertificateTargets.AsNoTracking()
            .Where(x => x.CertificateId == id || x.ServedCertificateId == id)
            .Select(x => new
            {
                x.Id,
                x.Host,
                x.Port,
                Environment = x.EnvironmentLabel,
                x.Source,
                x.MatchStatus,
                x.CheckStatus,
                x.CertificateId,
                x.ServedCertificateId,
                x.ServedNotAfter,
                x.LastCheckedAt,
                x.LastError,
                x.HaproxyInstanceId,
                Expected = x.Certificate == null ? null : new CertificateLink(
                    x.Certificate.Subject, x.Certificate.Issuer,
                    x.Certificate.NotBefore, x.Certificate.NotAfter,
                    x.Certificate.Thumbprint,
                    x.Certificate.SubjectAlternativeNames),
                Served = x.ServedCertificate == null ? null : new CertificateLink(
                    x.ServedCertificate.Subject, x.ServedCertificate.Issuer,
                    x.ServedCertificate.NotBefore, x.ServedCertificate.NotAfter,
                    x.ServedCertificate.Thumbprint,
                    x.ServedCertificate.SubjectAlternativeNames)
            })
            .ToListAsync(ct);

        var targetDtos = targets
            .Select(x => new CertificateTargetDto(
                x.Id, x.Host, x.Port, x.Environment, x.Source,
                x.MatchStatus, x.CheckStatus, x.CertificateId,
                x.ServedCertificateId,
                (x.Expected ?? x.Served)?.Subject,
                (x.Expected ?? x.Served)?.Issuer,
                (x.Expected ?? x.Served)?.NotBefore,
                (x.Expected ?? x.Served)?.NotAfter,
                x.ServedNotAfter,
                DaysRemaining(x.Expected ?? x.Served, now),
                (x.Expected ?? x.Served)?.Thumbprint,
                (x.Expected ?? x.Served)?.Sans,
                x.LastCheckedAt,
                x.LastError,
                x.HaproxyInstanceId))
            .OrderBy(x => Severity(x.CheckStatus))
            .ThenBy(x => x.Host, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var versions = await db.CertificateVersions.AsNoTracking()
            .Where(x => x.CertificateId == id)
            .OrderByDescending(x => x.Id)
            .Select(x => new CertificateVersionDto(
                x.Id, x.Thumbprint, x.NotBefore, x.NotAfter,
                x.Issuer, x.Subject, x.Source, x.CreatedAt))
            .ToListAsync(ct);

        var hasStoredKey = await db.CertificateKeys.AsNoTracking()
            .AnyAsync(x => x.CertificateId == id &&
                           (x.RetainUntil == null || x.RetainUntil > now), ct);

        var deployments = await db.CertificateDeployments.AsNoTracking()
            .Where(x => x.CertificateId == id)
            .OrderByDescending(x => x.Id)
            .Select(x => new CertificateDeploymentDto(
                x.Id,
                x.Kind,
                x.HaproxyInstanceId,
                x.ServerId,
                x.HaproxyInstance != null ? x.HaproxyInstance.Name
                    : x.Server != null ? x.Server.Name
                    : null,
                x.Path,
                x.KeyPath,
                x.StorageName,
                x.Status,
                x.LastError,
                x.LastDeployedAt,
                x.LastDeployedBy))
            .ToListAsync(ct);

        return new CertificateDetailDto(
            certificate.Id,
            certificate.Name,
            certificate.Source,
            certificate.Status,
            certificate.Subject,
            certificate.Issuer,
            certificate.SerialNumber,
            certificate.Thumbprint,
            certificate.NotBefore,
            certificate.NotAfter,
            certificate.SubjectAlternativeNames,
            certificate.KeyAlgorithm,
            certificate.HasPrivateKey,
            certificate.Owner,
            certificate.Notes,
            certificate.AutoRenew,
            certificate.RenewalDays,
            certificate.EnvironmentLabel,
            certificate.CreatedAt,
            certificate.UpdatedAt,
            targetDtos,
            versions,
            hasStoredKey,
            deployments);
    }

    private static CertificateTargetDto TargetDto(
        int id,
        string host,
        int port,
        string? environment,
        string source,
        string matchStatus,
        string checkStatus,
        int? certificateId,
        int? servedCertificateId,
        Certificate? certificate,
        DateTime? servedNotAfter,
        DateTime? lastCheckedAt,
        string? lastError,
        int? haproxyInstanceId,
        DateTime now) =>
        new(id, host, port, environment, source, matchStatus, checkStatus,
            certificateId, servedCertificateId, certificate?.Subject,
            certificate?.Issuer, certificate?.NotBefore, certificate?.NotAfter,
            servedNotAfter, DaysRemaining(certificate, now),
            certificate?.Thumbprint, certificate?.SubjectAlternativeNames,
            lastCheckedAt, lastError, haproxyInstanceId);

    private static string MatchStatusFor(CertificateTarget target)
    {
        if (target.ServedCertificateId is null) return "Unknown";
        return target.ServedCertificateId == target.CertificateId
            ? "Managed"
            : "Mismatch";
    }

    private static int? DaysRemaining(CertificateLink? certificate, DateTime now) =>
        certificate?.NotAfter is DateTime notAfter
            ? (int)Math.Floor((notAfter - now).TotalDays)
            : null;

    private static int? DaysRemaining(Certificate? certificate, DateTime now) =>
        certificate?.NotAfter is DateTime notAfter
            ? (int)Math.Floor((notAfter - now).TotalDays)
            : null;

    private static int ExpiringWithin(
        IReadOnlyList<CertificateTargetDto> targets,
        DateTime now,
        int days) =>
        targets.Count(x => x.NotAfter is DateTime notAfter &&
                           notAfter > now &&
                           notAfter <= now.AddDays(days));

    private static int Severity(string checkStatus) => checkStatus switch
    {
        "Expired" => 0,
        "HostnameMismatch" => 1,
        "Untrusted" => 2,
        "Unreachable" => 3,
        "Expiring" => 4,
        "NoCertificate" => 5,
        "Ok" => 7,
        _ => 6
    };

    private static async Task<string> ReadUploadAsync(
        IFormFile file,
        CancellationToken ct)
    {
        if (file.Length > MaxPemBytes)
            throw Guard.Unprocessable("Il file supera i 64 KB.");
        await using var stream = file.OpenReadStream();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, ct);
        if (memory.Length > MaxPemBytes)
            throw Guard.Unprocessable("Il file supera i 64 KB.");
        return Encoding.UTF8.GetString(memory.ToArray());
    }

    private static bool IsKeyField(string name) =>
        string.Equals(name, "privateKey", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "key", StringComparison.OrdinalIgnoreCase);

    private static string? CertificateName(X509Certificate2 leaf)
    {
        var commonName = leaf.GetNameInfo(X509NameType.SimpleName, false);
        return string.IsNullOrWhiteSpace(commonName) ? null : commonName.Trim();
    }

    private static bool? ParseBool(string? value) =>
        bool.TryParse(value, out var parsed) ? parsed : null;

    private static int? ParseInt(string? value) =>
        int.TryParse(value, out var parsed) ? parsed : null;

    private static string SafeFileName(string name)
    {
        var filtered = new string(name
            .Where(x => char.IsAsciiLetterOrDigit(x) || x is '.' or '_' or '-')
            .ToArray());
        if (filtered.Length == 0 || filtered is "." or ".." ||
            filtered.Contains("..", StringComparison.Ordinal))
            return "certificate";
        return filtered;
    }

    /// <summary>
    /// Explicit HAProxy storage name: a plain file name, no directories and no
    /// traversal. Absent value falls back to the certificate name.
    /// </summary>
    private static string? StorageName(string? value)
    {
        var text = Guard.OptionalText(value, "storageName", 200);
        if (text is null)
            return null;
        if (!char.IsAsciiLetterOrDigit(text[0]) ||
            !text.All(x => char.IsAsciiLetterOrDigit(x) || x is '.' or '_' or '-') ||
            text.Contains("..", StringComparison.Ordinal))
            throw Guard.Unprocessable("storageName contiene caratteri non consentiti.");
        return text;
    }

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))
            .ToLowerInvariant();

    private sealed record CertificateLink(
        string Subject,
        string Issuer,
        DateTime? NotBefore,
        DateTime? NotAfter,
        string Thumbprint,
        string Sans);
}

public sealed record CertificateOverviewDto(
    DateTime? CapturedAtUtc,
    CertificateTotalsDto Totals,
    IReadOnlyList<CertificateTargetDto> Targets);

public sealed record CertificateTotalsDto(
    int Targets,
    int Ok,
    int Expiring,
    int Expired,
    int Untrusted,
    int HostnameMismatch,
    int Unreachable,
    int NoCertificate,
    int Unknown,
    int Managed,
    int Unmanaged,
    int Mismatch,
    int Expiring7,
    int Expiring30);

public sealed record CertificateTargetDto(
    int Id,
    string Host,
    int Port,
    string? Environment,
    string Source,
    string MatchStatus,
    string CheckStatus,
    int? CertificateId,
    int? ServedCertificateId,
    string? Subject,
    string? Issuer,
    DateTime? NotBefore,
    DateTime? NotAfter,
    DateTime? ServedNotAfter,
    int? DaysRemaining,
    string? Thumbprint,
    string? Sans,
    DateTime? LastCheckedAt,
    string? LastError,
    int? HaproxyInstanceId);

public sealed record CertificateSummaryDto(
    int Id,
    string Name,
    string Source,
    string Status,
    string Subject,
    string Issuer,
    DateTime? NotBefore,
    DateTime? NotAfter,
    string SubjectAlternativeNames,
    bool HasPrivateKey,
    string? Owner,
    bool AutoRenew,
    int RenewalDays,
    string? Environment,
    int TargetCount,
    DateTime UpdatedAt);

public sealed record CertificateDetailDto(
    int Id,
    string Name,
    string Source,
    string Status,
    string Subject,
    string Issuer,
    string SerialNumber,
    string Thumbprint,
    DateTime? NotBefore,
    DateTime? NotAfter,
    string SubjectAlternativeNames,
    string KeyAlgorithm,
    bool HasPrivateKey,
    string? Owner,
    string? Notes,
    bool AutoRenew,
    int RenewalDays,
    string? Environment,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    IReadOnlyList<CertificateTargetDto> Targets,
    IReadOnlyList<CertificateVersionDto> Versions,
    bool HasStoredKey,
    IReadOnlyList<CertificateDeploymentDto> Deployments);

public sealed record CertificateVersionDto(
    int Id,
    string Thumbprint,
    DateTime? NotBefore,
    DateTime? NotAfter,
    string Issuer,
    string Subject,
    string Source,
    DateTime CreatedAt);

public sealed record CertificateDeploymentDto(
    int Id,
    string Kind,
    int? HaproxyInstanceId,
    int? ServerId,
    string? Target,
    string? Path,
    string? KeyPath,
    string? StorageName,
    string Status,
    string? LastError,
    DateTime? LastDeployedAt,
    string? LastDeployedBy);

public sealed record CertificateDeploymentInput(
    string Kind,
    int? HaproxyInstanceId,
    int? ServerId,
    string? Path,
    string? KeyPath,
    string? StorageName,
    string? ConfigPath);

public sealed record CertificateGenerateInput(
    string? Name,
    string CommonName,
    IReadOnlyList<string>? Sans,
    string KeyAlgorithm,
    int KeySize,
    int ValidityDays,
    string? Host,
    int? Port,
    string? Environment,
    string? Owner,
    string? Notes,
    bool AutoRenew,
    int? RenewalDays);

public sealed record CertificateAdoptInput(
    string? Owner,
    string? Notes,
    bool? AutoRenew,
    int? RenewalDays);

public sealed record CertificateKeyExportInput(string? Reason);

public sealed record CertificateKeyExportTokenDto(string Token, DateTime ExpiresAtUtc);

public sealed record CertificateRefreshResult(bool Started);

public sealed record CertificateInspectionDto(
    string Subject,
    string Issuer,
    string SerialNumber,
    string Thumbprint,
    DateTime NotBefore,
    DateTime NotAfter,
    string SubjectAlternativeNames,
    string KeyAlgorithm,
    string SuggestedName,
    string? SuggestedHost,
    bool HasPrivateKey,
    bool PrivateKeyMatches,
    string? PrivateKeyError);
