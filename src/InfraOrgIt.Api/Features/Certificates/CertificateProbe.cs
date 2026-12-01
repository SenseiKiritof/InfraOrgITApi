using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using InfraOrgIt.Api.Infrastructure.Persistence;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using InfraOrgIt.Api.Infrastructure.Ssh;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.Api.Features.Certificates;

public sealed record CertificateProbeResult(
    bool Reached,
    string? Error,
    string? Pem,
    string? Subject,
    string? Issuer,
    string? SerialNumber,
    string? Thumbprint,
    DateTime? NotBefore,
    DateTime? NotAfter,
    string? SubjectAlternativeNames,
    string? KeyAlgorithm,
    bool HostnameValid,
    bool ChainValid);

public interface ICertificateProbe
{
    Task<CertificateProbeResult> ProbeAsync(CertificateTarget target, CancellationToken ct);
}

/// <summary>
/// Reads the certificate served by a host. The direct TLS handshake accepts an
/// invalid certificate so the leaf and chain are always captured; when the host
/// is not reachable the probe retries with openssl over SSH on the source
/// server. Never logs PEM or key material.
/// </summary>
public sealed class CertificateProbe(
    InfraOrgItDbContext db,
    ISshConnector ssh,
    IOptions<CertificateOptions> options) : ICertificateProbe
{
    private const string BeginPem = "-----BEGIN CERTIFICATE-----";
    private const string EndPem = "-----END CERTIFICATE-----";
    private static readonly TimeSpan SshTimeout = TimeSpan.FromSeconds(20);

    public async Task<CertificateProbeResult> ProbeAsync(
        CertificateTarget target,
        CancellationToken ct)
    {
        var settings = options.Value;
        var host = NormalizeHost(target.Host);
        if (host is null)
            return Unreachable("Host non valido.");
        var port = target.Port is > 0 and <= 65535 ? target.Port : 443;

        if (!IsPortAllowed(port, settings.ProbeAllowedPorts))
            return Unreachable("Porta non consentita per il probe TLS.");

        var addressError = await ResolveAddressErrorAsync(host, settings, ct);
        if (addressError is not null) return Unreachable(addressError);

        var direct = await ProbeDirectAsync(host, port, ct);
        if (direct.Reached) return direct;

        if (settings.SshProbeEnabled && target.SourceServerId is int serverId)
        {
            var viaSsh = await ProbeOverSshAsync(serverId, host, port, ct);
            if (viaSsh is not null) return viaSsh;
        }

        return direct;
    }

    /// <summary>True when the port is listed in the probe allowlist.</summary>
    public static bool IsPortAllowed(int port, IReadOnlyCollection<int> allowedPorts) =>
        allowedPorts.Contains(port);

    /// <summary>
    /// True when the address must not be probed: loopback unless explicitly
    /// allowed, and link-local, unspecified or multicast ranges unless allowed.
    /// </summary>
    public static bool IsAddressBlocked(
        IPAddress address,
        bool allowLoopback,
        bool allowLinkLocal)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            if (bytes[0] == 127) return !allowLoopback;
            if (bytes[0] == 0) return !allowLinkLocal;
            if (bytes[0] == 169 && bytes[1] == 254) return !allowLinkLocal;
            if (bytes[0] is >= 224 and <= 239) return !allowLinkLocal;
            return false;
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        if (IPAddress.IsLoopback(address)) return !allowLoopback;
        if (address.Equals(IPAddress.IPv6Any)) return !allowLinkLocal;
        if (address.IsIPv6LinkLocal) return !allowLinkLocal;
        if (address.IsIPv6Multicast) return !allowLinkLocal;
        return false;
    }

    private static async Task<string?> ResolveAddressErrorAsync(
        string host,
        CertificateOptions settings,
        CancellationToken ct)
    {
        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, ct);
        }
        catch (Exception exception) when (exception is SocketException or ArgumentException)
        {
            // Unresolvable host: the direct and SSH attempts fail on their own.
            return null;
        }

        return addresses.Any(x =>
                IsAddressBlocked(x, settings.AllowLoopback, settings.AllowLinkLocal))
            ? "Indirizzo non consentito per il probe TLS."
            : null;
    }

    private async Task<CertificateProbeResult> ProbeDirectAsync(
        string host,
        int port,
        CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(
            Math.Clamp(options.Value.ProbeTimeoutSeconds, 1, 120));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        var policyErrors = SslPolicyErrors.RemoteCertificateNotAvailable;
        var chainDers = new List<byte[]>();
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, timeoutCts.Token);
            using var ssl = new SslStream(
                tcp.GetStream(),
                false,
                (_, certificate, chain, errors) =>
                {
                    policyErrors = errors;
                    chainDers.Clear();
                    if (chain is not null)
                    {
                        foreach (var element in chain.ChainElements)
                            AddDer(chainDers, element.Certificate);
                    }
                    else if (certificate is not null)
                    {
                        AddDer(chainDers, certificate);
                    }

                    return true;
                });
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, timeoutCts.Token);

            if (chainDers.Count == 0)
            {
                // Handshake completed without a certificate: the host serves TLS
                // but nothing we can evaluate.
                return new CertificateProbeResult(
                    true, null, null, null, null, null, null,
                    null, null, null, null, false, false);
            }

            var certificates = LoadChain(chainDers);
            if (certificates.Count == 0)
                return Unreachable("Certificato non leggibile.");

            var leaf = certificates[0];
            var chain = certificates.Skip(1).ToList();
            var chainValid = EvaluateChain(leaf, chain, policyErrors);
            return Describe(leaf, chain, chainValid, host);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Unreachable("Timeout della connessione TLS.");
        }
        catch (Exception exception)
        {
            return Unreachable(exception.Message);
        }
    }

    private async Task<CertificateProbeResult?> ProbeOverSshAsync(
        int serverId,
        string host,
        int port,
        CancellationToken ct)
    {
        var server = await db.Servers
            .Include(x => x.Credential)
            .SingleOrDefaultAsync(x => x.Id == serverId, ct);
        if (server is null || server.Credential is null) return null;

        await using var session = await ssh.ConnectAsync(server, ct);
        var script =
            $"timeout 15 openssl s_client -connect 127.0.0.1:{port}" +
            $" -servername '{host}' -showcerts </dev/null 2>/dev/null";
        var output = await session.RunAsync(script, SshTimeout, ct);
        if (output.TimedOut)
            return Unreachable("Timeout della sonda openssl via SSH.");

        var blocks = ExtractPemBlocks(output.Output);
        if (blocks.Count == 0)
            return Unreachable(
                "openssl non disponibile o nessun certificato ricevuto via SSH.");

        var certificates = new List<X509Certificate2>();
        foreach (var block in blocks)
        {
            try
            {
                certificates.Add(X509Certificate2.CreateFromPem(block));
            }
            catch (CryptographicException)
            {
                // Skip a block that is not a readable certificate.
            }
        }

        if (certificates.Count == 0)
            return Unreachable("Certificato non leggibile restituito da openssl.");

        var leaf = certificates[0];
        var chain = certificates.Skip(1).ToList();
        var chainValid =
            ValidatesWithSystemTrust(leaf, chain) ||
            ValidatesWithTrustedRoots(leaf, chain);
        return Describe(leaf, chain, chainValid, host);
    }

    private bool EvaluateChain(
        X509Certificate2 leaf,
        IReadOnlyList<X509Certificate2> chain,
        SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;
        if ((errors & SslPolicyErrors.RemoteCertificateChainErrors) == 0)
            return true;
        return ValidatesWithTrustedRoots(leaf, chain);
    }

    private bool ValidatesWithSystemTrust(
        X509Certificate2 leaf,
        IReadOnlyList<X509Certificate2> chain)
    {
        using var validator = new X509Chain();
        validator.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        foreach (var certificate in chain)
            validator.ChainPolicy.ExtraStore.Add(certificate);
        return validator.Build(leaf);
    }

    private bool ValidatesWithTrustedRoots(
        X509Certificate2 leaf,
        IReadOnlyList<X509Certificate2> chain)
    {
        var roots = ParsePem(options.Value.TrustedRootsPem);
        if (roots.Count == 0) return false;

        using var validator = new X509Chain();
        validator.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        validator.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        validator.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        foreach (var root in roots)
            validator.ChainPolicy.CustomTrustStore.Add(root);
        foreach (var certificate in chain)
            validator.ChainPolicy.ExtraStore.Add(certificate);
        return validator.Build(leaf);
    }

    /// <summary>Builds the observable metadata from a leaf and its chain.</summary>
    public static CertificateProbeResult Describe(
        X509Certificate2 leaf,
        IReadOnlyList<X509Certificate2> chain,
        bool chainValid,
        string host)
    {
        var pemBlocks = new List<string> { leaf.ExportCertificatePem() };
        pemBlocks.AddRange(chain.Select(x => x.ExportCertificatePem()));

        return new CertificateProbeResult(
            true,
            null,
            string.Join('\n', pemBlocks),
            Clip(leaf.Subject, 500),
            Clip(leaf.Issuer, 500),
            Clip(leaf.SerialNumber, 100),
            ThumbprintOf(leaf),
            leaf.NotBefore.ToUniversalTime(),
            leaf.NotAfter.ToUniversalTime(),
            Clip(DnsNames(leaf), 1000),
            KeyAlgorithmOf(leaf),
            MatchesHostname(leaf, host),
            chainValid);
    }

    /// <summary>SHA-256 of the DER encoding, lowercase hex.</summary>
    public static string ThumbprintOf(X509Certificate2 certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();

    /// <summary>DNS names of the SAN extension, comma separated; null when absent.</summary>
    public static string? DnsNames(X509Certificate2 certificate)
    {
        var extension = certificate.Extensions
            .OfType<X509SubjectAlternativeNameExtension>()
            .FirstOrDefault();
        if (extension is null) return null;
        var names = extension.EnumerateDnsNames().ToList();
        return names.Count == 0 ? null : string.Join(",", names);
    }

    public static string KeyAlgorithmOf(X509Certificate2 certificate)
    {
        using (var rsa = certificate.GetRSAPublicKey())
        {
            if (rsa is not null) return "RSA";
        }

        using (var ecdsa = certificate.GetECDsaPublicKey())
        {
            if (ecdsa is not null) return "ECDSA";
        }

        return "";
    }

    /// <summary>
    /// True when the certificate is valid for the host: exact DNS SAN, one level
    /// wildcard SAN, or the CN when the SAN has no DNS names. IP literals match
    /// the IP SAN entries only. Case-insensitive.
    /// </summary>
    public static bool MatchesHostname(X509Certificate2 certificate, string host)
    {
        var target = NormalizeHost(host);
        if (target is null) return false;

        var extension = certificate.Extensions
            .OfType<X509SubjectAlternativeNameExtension>()
            .FirstOrDefault();

        if (IPAddress.TryParse(target, out var address))
        {
            return extension is not null &&
                   extension.EnumerateIPAddresses().Any(x => x.Equals(address));
        }

        var names = new List<string>();
        if (extension is not null) names.AddRange(extension.EnumerateDnsNames());
        if (names.Count == 0)
        {
            var commonName = certificate.GetNameInfo(X509NameType.SimpleName, false);
            if (!string.IsNullOrWhiteSpace(commonName)) names.Add(commonName);
        }

        return names.Any(name => MatchesDnsName(name, target));
    }

    private static bool MatchesDnsName(string pattern, string host)
    {
        var candidate = pattern.Trim().TrimEnd('.').ToLowerInvariant();
        if (candidate.Length == 0) return false;
        if (candidate == host) return true;
        if (!candidate.StartsWith("*.", StringComparison.Ordinal)) return false;
        var suffix = candidate[1..];
        if (!host.EndsWith(suffix, StringComparison.Ordinal)) return false;
        var label = host[..^suffix.Length];
        return label.Length > 0 && !label.Contains('.');
    }

    /// <summary>Lower-case host without scheme, path, port, wildcard or trailing dot.</summary>
    public static string? NormalizeHost(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var host = value.Trim();
        var scheme = host.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) host = host[(scheme + 3)..];
        var slash = host.IndexOf('/');
        if (slash >= 0) host = host[..slash];
        var at = host.IndexOf('@');
        if (at >= 0) host = host[(at + 1)..];
        host = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0 || host.Length > 200) return null;

        if (!IPAddress.TryParse(host, out _))
        {
            var colon = host.IndexOf(':');
            if (colon >= 0) host = host[..colon];
            if (host.Length == 0) return null;
            if (!host.All(IsHostChar)) return null;
            if (host.StartsWith('.') || host.StartsWith('-') || host.EndsWith('-'))
                return null;
        }

        return host;
    }

    private static bool IsHostChar(char value) =>
        char.IsAsciiLetterOrDigit(value) || value is '.' or '-' or '_';

    /// <summary>All PEM certificate blocks found in the text, in order.</summary>
    public static IReadOnlyList<string> ExtractPemBlocks(string? text)
    {
        var blocks = new List<string>();
        if (string.IsNullOrEmpty(text)) return blocks;

        var index = 0;
        while (true)
        {
            var start = text.IndexOf(BeginPem, index, StringComparison.Ordinal);
            if (start < 0) break;
            var end = text.IndexOf(EndPem, start, StringComparison.Ordinal);
            if (end < 0) break;
            end += EndPem.Length;
            blocks.Add(text[start..end]);
            index = end;
        }

        return blocks;
    }

    /// <summary>Parses every PEM certificate block, skipping unreadable ones.</summary>
    public static IReadOnlyList<X509Certificate2> ParsePem(string? pem)
    {
        var certificates = new List<X509Certificate2>();
        foreach (var block in ExtractPemBlocks(pem))
        {
            try
            {
                certificates.Add(X509Certificate2.CreateFromPem(block));
            }
            catch (CryptographicException)
            {
                // Not a readable certificate: ignore.
            }
        }

        return certificates;
    }

    /// <summary>Target status from the probe outcome; matching is done by the runner.</summary>
    public static string EvaluateStatus(
        CertificateProbeResult result,
        DateTime now,
        int warningDays,
        int criticalDays)
    {
        if (!result.Reached) return "Unreachable";
        if (result.NotAfter is not DateTime notAfter) return "NoCertificate";
        if (notAfter <= now) return "Expired";
        if (result.NotBefore is DateTime notBefore && notBefore > now) return "Expired";
        if (!result.HostnameValid) return "HostnameMismatch";
        if (!result.ChainValid) return "Untrusted";
        var window = Math.Max(warningDays, criticalDays);
        return notAfter <= now.AddDays(window) ? "Expiring" : "Ok";
    }

    /// <summary>Inventory status of a certificate record.</summary>
    public static string CertificateStatus(
        DateTime? notAfter,
        DateTime now,
        int warningDays)
    {
        if (notAfter is not DateTime value) return "Unknown";
        if (value < now) return "Expired";
        return value <= now.AddDays(warningDays) ? "Expiring" : "Valid";
    }

    private static void AddDer(List<byte[]> target, X509Certificate certificate)
    {
        try
        {
            target.Add(certificate.Export(X509ContentType.Cert));
        }
        catch (CryptographicException)
        {
            // An element that cannot be exported adds nothing to the chain.
        }
    }

    private static List<X509Certificate2> LoadChain(IEnumerable<byte[]> ders)
    {
        var certificates = new List<X509Certificate2>();
        foreach (var der in ders)
        {
            if (der.Length == 0) continue;
            certificates.Add(X509CertificateLoader.LoadCertificate(der));
        }

        return certificates;
    }

    private static CertificateProbeResult Unreachable(string? error) =>
        new(false, Clip(error, 500), null, null, null, null, null,
            null, null, null, null, false, false);

    /// <summary>Trims a value to the column length.</summary>
    public static string? Clip(string? value, int max)
    {
        if (value is null) return null;
        return value.Length <= max ? value : value[..max];
    }
}
