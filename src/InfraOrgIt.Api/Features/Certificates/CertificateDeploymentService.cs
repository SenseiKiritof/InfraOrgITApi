using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using InfraOrgIt.Api.BuildingBlocks.Audit;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.BuildingBlocks.Validation;
using InfraOrgIt.Api.Features.Haproxy;
using InfraOrgIt.Api.Infrastructure.Files;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using InfraOrgIt.Api.Infrastructure.Ssh;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.Api.Features.Certificates;

public interface ICertificateDeploymentExecutor
{
    Task<CertificateDeployment> ExecuteAsync(
        CertificateDeployment deployment,
        ClaimsPrincipal user,
        CancellationToken ct);

    /// <summary>
    /// Removes a certificate from one HAProxy instance's storage. This is a
    /// deploy-side operation, not a catalogue delete: the certificate record
    /// stays, only the file on that node goes. Refuses while the running
    /// configuration still references the file.
    /// </summary>
    Task RemoveFromStorageAsync(
        int haproxyInstanceId,
        string storageName,
        ClaimsPrincipal user,
        CancellationToken ct);
}

/// <summary>
/// Runs a certificate deploy. HaproxyStorage uploads the combined PEM (leaf,
/// private key, chain) to the HAProxy Data Plane API storage with replace
/// semantics; HaproxyPath and NginxPath write the PEM files over SFTP and reload
/// the local service, restoring the previous files when the reload fails. Key
/// material is decrypted only in memory and never logged.
/// </summary>
public sealed partial class CertificateDeploymentService(
    InfraOrgItDbContext db,
    CertificateKeyCipher cipher,
    HaproxyClientFactory factory,
    HaproxyClientCache cache,
    ICertificateProbe probe,
    ISshConnector ssh,
    ServerCredentialResolver credentials,
    IOptions<CertificateOptions> options,
    IAuditService audit) : ICertificateDeploymentExecutor
{
    private static readonly TimeSpan ReloadTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PermissionTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Un deploy per destinazione alla volta: upload, backup, permessi e
    /// rollback non devono intrecciarsi sullo stesso path. Le chiavi sono
    /// limitate dal numero di deployment configurati, quindi non si rimuovono.
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> DeployLocks = new();

    public async Task<CertificateDeployment> ExecuteAsync(
        CertificateDeployment deployment,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        var gate = DeployLocks.GetOrAdd(
            DeployLockKey(deployment), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return await ExecuteCoreAsync(deployment, user, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private static string DeployLockKey(CertificateDeployment deployment) =>
        string.Join('|', deployment.Kind, deployment.HaproxyInstanceId,
            deployment.ServerId, deployment.Path, deployment.KeyPath,
            deployment.StorageName);

    private async Task<CertificateDeployment> ExecuteCoreAsync(
        CertificateDeployment deployment,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        var certificate = await db.Certificates
            .FirstOrDefaultAsync(x => x.Id == deployment.CertificateId, ct)
            ?? throw Guard.NotFound("Certificato", deployment.CertificateId);

        var instance = deployment.HaproxyInstanceId is int instanceId
            ? await db.HaproxyInstances
                .Include(x => x.Server).ThenInclude(x => x!.Credential)
                .FirstOrDefaultAsync(x => x.Id == instanceId, ct)
                ?? throw Guard.NotFound("Istanza HAProxy", instanceId)
            : null;

        Server? server = instance?.Server;
        if (server is null && deployment.ServerId is int serverId)
        {
            server = await db.Servers
                .Include(x => x.Credential)
                .FirstOrDefaultAsync(x => x.Id == serverId, ct)
                ?? throw Guard.NotFound("Server", serverId);
        }

        if (server is null)
            throw Guard.Unprocessable(
                "Il deploy non ha un server di destinazione.");

        var now = DateTime.UtcNow;
        var version = await db.CertificateVersions
            .Where(x => x.CertificateId == certificate.Id)
            .OrderBy(x => x.NotAfter == null ? 1 : 0)
            .ThenByDescending(x => x.NotAfter)
            .ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(ct)
            ?? throw Guard.Unprocessable(
                "Nessuna versione del certificato da distribuire.");

        var parsed = CertificateProbe.ParsePem(version.Pem);
        foreach (var item in parsed) item.Dispose();
        if (parsed.Count == 0)
            throw Guard.Unprocessable(
                "Il PEM del certificato non è leggibile.");

        var key = await db.CertificateKeys
            .Where(x => x.CertificateId == certificate.Id &&
                        (x.RetainUntil == null || x.RetainUntil > now))
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.CertificateVersion!.NotAfter)
            .ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(ct)
            ?? throw Guard.Unprocessable(
                "Chiave privata non disponibile per il deploy.");

        var privateKeyPem = cipher.Decrypt(key.Ciphertext, key.KeyVersion);
        key.LastAccessedAt = now;

        try
        {
            (string Status, string? Warning) result;
            if (deployment.Kind == "HaproxyStorage")
            {
                result = await DeployStorageAsync(
                    certificate, deployment, instance!, server, version.Pem,
                    privateKeyPem, ct);
            }
            else
            {
                result = await DeployFilesAsync(
                    certificate, deployment, instance, server, version.Pem,
                    privateKeyPem, ct);
            }

            deployment.CertificateVersionId = version.Id;
            deployment.Status = result.Status;
            deployment.LastError = CertificateSecrets.Redact(result.Warning, 500);
            deployment.LastDeployedAt = DateTime.UtcNow;
            deployment.LastDeployedBy = user.Identity?.Name;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            deployment.Status = "Error";
            deployment.LastError = CertificateSecrets.Redact(exception.Message, 500);
            await db.SaveChangesAsync(ct);

            await RecordAuditAsync(user, certificate, deployment, server.Id, ct);

            throw new ApiException(
                StatusCodes.Status502BadGateway, "deploy_failed",
                $"Deploy {deployment.Kind} non riuscito: " +
                (CertificateSecrets.Redact(exception.Message, 500) ?? "errore."),
                exception);
        }

        await RecordAuditAsync(user, certificate, deployment, server.Id, ct);
        return deployment;
    }

    /// <summary>
    /// Removes one certificate file from the node's storage. The catalogue is
    /// not touched: this is the "remove from this instance" action, and the
    /// record with its version and key stays available for other targets.
    ///
    /// Order matters: read the raw configuration and refuse while a bind or a
    /// crt-list still points at the file, because HAProxy will not reload with
    /// a missing crt. The reload wait lives in the client's delete call.
    /// </summary>
    public async Task RemoveFromStorageAsync(
        int haproxyInstanceId,
        string storageName,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        var name = (storageName ?? "").Trim();
        if (name.Length == 0)
            throw Guard.Unprocessable("Il nome del certificato è obbligatorio.");

        var instance = await db.HaproxyInstances
            .Include(x => x.Server).ThenInclude(x => x!.Credential)
            .FirstOrDefaultAsync(x => x.Id == haproxyInstanceId, ct)
            ?? throw Guard.NotFound("Istanza HAProxy", haproxyInstanceId);
        var server = instance.Server
            ?? throw Guard.Unprocessable(
                "L'istanza HAProxy non ha un server associato.");

        var gate = DeployLocks.GetOrAdd(
            $"delete|{haproxyInstanceId}|{name}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var client = await factory.CreateAsync(
                instance, server, ct);
            var managed = await client.ListManagedCertificatesAsync(ct);
            managed.TryGetValue(name, out var fullPath);
            var raw = (await client.GetRawConfigurationAsync(ct)).Raw;

            // Referenced first: that answer is the same whether the file sits in
            // the managed directory or outside it, and the operator needs the
            // real reason, not "not managed".
            if (HaproxyEndpoints.ReferencesCertificate(raw, name, fullPath))
                throw Guard.Unprocessable(
                    "Il certificato è referenziato da bind o crt-list: rimuovere i riferimenti prima di eliminarlo.");

            await RequireManagedStorageAsync(managed, raw, name, instance);

            await client.DeleteCertificateAsync(name, ct);
            await cache.InvalidateAsync(instance.Id);
        }
        finally
        {
            gate.Release();
        }

        await audit.RecordAsync(AuditEntries.Change(
            user, "certificate.storage.remove", "HaproxyInstance",
            haproxyInstanceId,
            serverId: server.Id,
            detail: new { storageName = name }), ct);
    }

    /// <summary>
    /// A bind can reference a file the Data Plane API does not manage (a
    /// hand-placed PEM under /etc/haproxy/certs, for instance). The storage
    /// endpoints can only act on their own directory, so a raw 404 or 500 would
    /// tell the operator nothing: refuse with a message that names the cause and
    /// the path the configuration points at.
    /// </summary>
    private static Task RequireManagedStorageAsync(
        IReadOnlyDictionary<string, string> managed,
        string raw,
        string name,
        HaproxyInstance instance)
    {
        if (managed.ContainsKey(name)) return Task.CompletedTask;

        managed.TryGetValue(name, out var fullPath);
        var referenced = HaproxyEndpoints.ReferencedCertificatePaths(
            raw, name, fullPath);
        var where = referenced.Count > 0
            ? $" La configurazione lo usa da: {string.Join(", ", referenced)}."
            : "";
        throw Guard.Unprocessable(
            $"Il certificato {name} non è nello storage gestito dalla Data Plane API " +
            $"dell'istanza {instance.Name}: non è possibile sostituirlo o eliminarlo da qui." +
            where);
    }

    private async Task<(string Status, string? Warning)> DeployStorageAsync(
        Certificate certificate,
        CertificateDeployment deployment,
        HaproxyInstance instance,
        Server server,
        string publicPem,
        string privateKeyPem,
        CancellationToken ct)
    {
        var combinedPem = BuildHaproxyPem(publicPem, privateKeyPem);
        var storageName = string.IsNullOrWhiteSpace(deployment.StorageName)
            ? certificate.Name
            : deployment.StorageName;

        await using var client = await factory.CreateAsync(instance, server, ct);

        // Replacing a file the storage manages is always allowed, even when a
        // directory operand references it: the file is exactly where HAProxy
        // reads it. Only a reference from outside the managed storage is
        // refused, because writing there would not be picked up.
        var managed = await client.ListManagedCertificatesAsync(ct);
        if (!managed.ContainsKey(storageName))
        {
            var raw = (await client.GetRawConfigurationAsync(ct)).Raw;
            // No full path here: the file is not in the listing at all, so a
            // directory operand counts as covering the name.
            var referenced = HaproxyEndpoints.ReferencedCertificatePaths(
                raw, storageName);
            if (referenced.Count > 0)
                throw Guard.Unprocessable(
                    $"Il certificato {storageName} non è nello storage gestito dalla " +
                    $"Data Plane API dell'istanza {instance.Name}: la configurazione lo " +
                    $"usa da {string.Join(", ", referenced)}. Sostituirlo da qui non " +
                    "avrebbe effetto; va aggiornato il file sul nodo.");
        }

        var previous = await client.DownloadCertificateAsync(storageName, ct);
        await client.UploadOrReplaceCertificateAsync(storageName, combinedPem, ct);
        await cache.InvalidateAsync(instance.Id);

        var verified = await VerifyServedAsync(certificate, deployment, ct);
        if (verified.Status == "Mismatch" && !string.IsNullOrEmpty(previous))
        {
            await client.UploadOrReplaceCertificateAsync(
                storageName, previous, ct);
            await cache.InvalidateAsync(instance.Id);
            return ("Mismatch",
                (verified.Warning ?? "") +
                " Ripristinato il certificato precedente.");
        }
        return verified;
    }

    private async Task<(string Status, string? Warning)> DeployFilesAsync(
        Certificate certificate,
        CertificateDeployment deployment,
        HaproxyInstance? instance,
        Server server,
        string publicPem,
        string privateKeyPem,
        CancellationToken ct)
    {
        var isHaproxy = deployment.Kind == "HaproxyPath";
        var roots = options.Value.AllowedDeploymentRoots;
        var path = CertificateDeploymentPaths.EnsureAllowed(
            deployment.Path ?? throw Guard.Unprocessable(
                "Il campo path è obbligatorio."), roots);

        var certificateContent = isHaproxy
            ? BuildHaproxyPem(publicPem, privateKeyPem)
            : BuildNginxCertPem(publicPem);

        string? keyPath = null;
        string? keyContent = null;
        if (!isHaproxy)
        {
            keyPath = CertificateDeploymentPaths.EnsureAllowed(
                deployment.KeyPath ?? throw Guard.Unprocessable(
                    "Il campo keyPath è obbligatorio per NginxPath."), roots);
            keyContent = CertificateKeyMaterial.ExtractPrivateKeyPem(privateKeyPem)
                ?? throw Guard.Unprocessable(
                    "Chiave privata non disponibile per il deploy.");
        }

        var configPath = isHaproxy ? HaproxyConfigPath(deployment, instance) : null;
        var credential = server.Credential
            ?? throw Guard.Unprocessable(
                "Serve una credenziale SSH per il deploy su file.");

        var uploads = new List<(string Path, byte[]? Previous)>();
        await using var sftp = await ssh.OpenSftpAsync(
            server, credential, server.SshPort, ct);
        try
        {
            uploads.Add(await UploadWithBackupAsync(sftp, path, certificateContent, ct));
            if (keyPath is not null && keyContent is not null)
                uploads.Add(await UploadWithBackupAsync(
                    sftp, keyPath, keyContent + "\n", ct));

            await ApplyFilePermissionsAsync(
                server, credential,
                PermissionPlan(isHaproxy, path, keyPath), ct);

            await ReloadAsync(
                deployment.Kind, configPath, server, credential, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var restored = await RollbackAsync(
                sftp, uploads, deployment.Kind, configPath, server, credential, ct);
            throw new DeployFailedException($"{exception.Message}{restored}");
        }

        return await VerifyServedAsync(certificate, deployment, ct);
    }

    /// <summary>
    /// Uploads over SFTP: reads the previous content in memory, replaces the
    /// file and leaves the old bytes in "{path}.bak" when the file existed.
    /// </summary>
    private static async Task<(string Path, byte[]? Previous)> UploadWithBackupAsync(
        IFileTransferSession sftp,
        string path,
        string content,
        CancellationToken ct)
    {
        byte[]? previous = null;
        try
        {
            using var buffer = new MemoryStream();
            await sftp.DownloadAsync(path, buffer, ct);
            previous = buffer.ToArray();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The file is missing: nothing to back up or restore.
        }

        await using (var source = new MemoryStream(Encoding.UTF8.GetBytes(content)))
        {
            await sftp.UploadAsync(path, source, ct);
        }

        if (previous is not null)
        {
            await using var backup = new MemoryStream(previous);
            await sftp.UploadAsync(path + ".bak", backup, ct);
        }

        return (path, previous);
    }

    /// <summary>
    /// Restores the previous files (or deletes the ones that did not exist) and
    /// reloads the service again. Returns an empty string when the restore
    /// completed, otherwise the problems found.
    /// </summary>
    private async Task<string> RollbackAsync(
        IFileTransferSession sftp,
        IReadOnlyList<(string Path, byte[]? Previous)> uploads,
        string kind,
        string? configPath,
        Server server,
        ServerCredential credential,
        CancellationToken ct)
    {
        var problems = new List<string>();
        foreach (var (path, previous) in Enumerable.Reverse(uploads))
        {
            try
            {
                if (previous is null)
                {
                    await sftp.DeleteAsync(path, isDirectory: false, ct);
                }
                else
                {
                    await using var source = new MemoryStream(previous);
                    await sftp.UploadAsync(path, source, ct);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                problems.Add(CertificateSecrets.Redact(
                    $"{path}: {exception.Message}", 500) ?? path);
            }
        }

        try
        {
            await ReloadAsync(kind, configPath, server, credential, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            problems.Add(CertificateSecrets.Redact(
                $"reload di ripristino: {exception.Message}", 500)
                ?? "reload di ripristino non riuscito");
        }

        return problems.Count == 0
            ? ""
            : " Ripristino incompleto: " + string.Join("; ", problems);
    }

    private static IReadOnlyList<(string Path, string Mode)> PermissionPlan(
        bool isHaproxy,
        string path,
        string? keyPath)
    {
        var plan = new List<(string Path, string Mode)>();
        if (!isHaproxy && keyPath is not null)
        {
            // nginx: certificato leggibile, chiave privata solo per il servizio.
            plan.Add((path, "644"));
            plan.Add((path + ".bak", "644"));
            plan.Add((keyPath, "600"));
            plan.Add((keyPath + ".bak", "600"));
            return plan;
        }

        plan.Add((path, "600"));
        plan.Add((path + ".bak", "600"));
        return plan;
    }

    /// <summary>
    /// Tightens the remote file modes after the upload: the copied ".bak"
    /// files would otherwise keep the uploader's mode. The paths are already
    /// allowlisted; the "test" guard skips the backups that do not exist.
    /// </summary>
    private async Task ApplyFilePermissionsAsync(
        Server server,
        ServerCredential credential,
        IReadOnlyList<(string Path, string Mode)> files,
        CancellationToken ct)
    {
        if (files.Count == 0) return;

        var command = string.Join('\n', files.Select(x =>
            $"test ! -f \"{x.Path}\" || chmod {x.Mode} \"{x.Path}\""));

        await using var session = await ssh.ConnectAsync(server, ct);
        var sudo = credentials.ResolveSudo(credential);
        var result = await session.RunSudoAsync(
            command, sudo, PermissionTimeout, ct);

        if (result.TimedOut)
            throw new DeployFailedException(
                "Timeout durante l'impostazione dei permessi dei file.");
        if (result.ExitCode is not 0)
            throw new DeployFailedException(
                CertificateSecrets.Redact(
                    $"Permessi dei file non impostati (exit {result.ExitCode}): {result.Output}",
                    500) ?? "Permessi dei file non impostati.");
    }

    private async Task ReloadAsync(
        string kind,
        string? configPath,
        Server server,
        ServerCredential credential,
        CancellationToken ct)
    {
        var command = kind == "HaproxyPath"
            ? $"haproxy -c -f {configPath} && systemctl reload haproxy"
            : "nginx -t && systemctl reload nginx";

        await using var session = await ssh.ConnectAsync(server, ct);
        var sudo = credentials.ResolveSudo(credential);
        var result = await session.RunSudoAsync(
            command, sudo, ReloadTimeout, ct);

        if (result.TimedOut)
            throw new DeployFailedException("Timeout durante il reload del servizio.");
        if (result.ExitCode is not 0)
            throw new DeployFailedException(
                CertificateSecrets.Redact(
                    $"Reload non riuscito (exit {result.ExitCode}): {result.Output}",
                    500) ?? "Reload non riuscito.");
    }

    private string HaproxyConfigPath(
        CertificateDeployment deployment,
        HaproxyInstance? instance)
    {
        var config = deployment.ConfigPath
            ?? instance?.DetectedConfigPath
            ?? "/etc/haproxy/haproxy.cfg";
        if (!ConfigPathPattern().IsMatch(config))
            throw Guard.Unprocessable(
                $"Il percorso di configurazione HAProxy non è valido: {config}.");
        return CertificateDeploymentPaths.EnsureAllowed(
            config, options.Value.AllowedDeploymentRoots);
    }

    private async Task<(string Status, string? Warning)> VerifyServedAsync(
        Certificate certificate,
        CertificateDeployment deployment,
        CancellationToken ct)
    {
        var hosts = (certificate.SubjectAlternativeNames ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(CertificateProbe.NormalizeHost)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (hosts.Count == 0) return ("Ok", null);

        IQueryable<CertificateTarget> targets =
            db.CertificateTargets.AsNoTracking().Where(x => x.IsActive);
        if (deployment.Kind == "NginxPath")
        {
            if (deployment.ServerId is not int serverId) return ("Ok", null);
            targets = targets.Where(x => x.SourceServerId == serverId);
        }
        else
        {
            if (deployment.HaproxyInstanceId is not int instanceId)
                return ("Ok", null);
            targets = targets.Where(x => x.HaproxyInstanceId == instanceId);
        }

        var target = await targets
            .Where(x => hosts.Contains(x.Host))
            .OrderBy(x => x.Id)
            .FirstOrDefaultAsync(ct);
        if (target is null) return ("Ok", null);

        try
        {
            var result = await probe.ProbeAsync(target, ct);
            if (!result.Reached)
                return ("Ok", "Certificato caricato; verifica TLS non riuscita: " +
                    (result.Error ?? "host non raggiungibile."));
            if (result.Thumbprint is null)
                return ("Ok", "Certificato caricato; nessun certificato servito rilevato.");
            return string.Equals(
                result.Thumbprint, certificate.Thumbprint,
                StringComparison.OrdinalIgnoreCase)
                ? ("Verified", null)
                : ("Mismatch",
                    "L'host serve un certificato diverso da quello caricato.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return ("Ok", CertificateProbe.Clip(
                "Verifica TLS non riuscita: " + exception.Message, 500));
        }
    }

    private Task RecordAuditAsync(
        ClaimsPrincipal user,
        Certificate certificate,
        CertificateDeployment deployment,
        int serverId,
        CancellationToken ct) =>
        audit.RecordAsync(AuditEntries.Change(
            user, "certificate.deploy", "Certificate", certificate.Id,
            serverId: serverId,
            detail: new
            {
                kind = deployment.Kind,
                path = deployment.Path,
                keyPath = deployment.KeyPath,
                storageName = deployment.StorageName,
                result = deployment.Status,
                warning = CertificateSecrets.Redact(deployment.LastError, 500)
            }), ct);

    /// <summary>Leaf and chain PEM blocks of a public certificate, in order.</summary>
    public static (string LeafPem, string ChainPem) SplitPublicPem(string publicPem)
    {
        var blocks = CertificateProbe.ExtractPemBlocks(publicPem);
        if (blocks.Count == 0)
            throw Guard.Unprocessable("Il PEM del certificato non è leggibile.");

        return (blocks[0], string.Join('\n', blocks.Skip(1)));
    }

    /// <summary>
    /// Combined PEM for the HAProxy path deploy: leaf, private key and chain,
    /// in the order HAProxy expects for a combined PEM storage file.
    /// </summary>
    public static string BuildHaproxyPem(string publicPem, string privateKeyPem) =>
        BuildCombinedPem(publicPem, privateKeyPem);

    /// <summary>Certificate file for nginx: leaf followed by the chain.</summary>
    public static string BuildNginxCertPem(string publicPem)
    {
        var (leaf, chain) = SplitPublicPem(publicPem);
        return string.IsNullOrEmpty(chain)
            ? leaf + "\n"
            : leaf + "\n" + chain + "\n";
    }

    /// <summary>
    /// Combines leaf certificate, private key and chain in the order HAProxy
    /// expects for a combined PEM storage file.
    /// </summary>
    public static string BuildCombinedPem(string publicPem, string privateKeyPem)
    {
        var blocks = CertificateProbe.ExtractPemBlocks(publicPem);
        if (blocks.Count == 0)
            throw Guard.Unprocessable("Il PEM del certificato non è leggibile.");

        var key = CertificateKeyMaterial.ExtractPrivateKeyPem(privateKeyPem)
            ?? throw Guard.Unprocessable(
                "Chiave privata non disponibile per il deploy.");

        var parts = new List<string> { blocks[0], key };
        parts.AddRange(blocks.Skip(1));
        return string.Join('\n', parts) + "\n";
    }

    [GeneratedRegex("^/[A-Za-z0-9._/-]+$")]
    private static partial Regex ConfigPathPattern();

    private sealed class DeployFailedException(string message) : Exception(message);
}
