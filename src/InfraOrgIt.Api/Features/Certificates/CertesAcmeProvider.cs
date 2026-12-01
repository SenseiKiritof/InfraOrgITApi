using System.Security.Cryptography.X509Certificates;
using Certes;
using Certes.Acme;
using Certes.Acme.Resource;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// ACME client backed by Certes. Never logs account or certificate keys; every
/// failure surfaces as an exception with the CA detail.
/// </summary>
public sealed class CertesAcmeProvider(IOptions<AcmeOptions> options) : IAcmeProvider
{
    private static readonly TimeSpan PollDelay = TimeSpan.FromSeconds(3);

    public async Task<string> EnsureAccountAsync(
        string directoryUrl,
        string email,
        string? existingAccountKeyPem,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (string.IsNullOrWhiteSpace(existingAccountKeyPem))
            {
                var acme = new AcmeContext(new Uri(directoryUrl));
                await acme.NewAccount(email, true);
                return acme.AccountKey.ToPem();
            }

            var existing = new AcmeContext(
                new Uri(directoryUrl), KeyFactory.FromPem(existingAccountKeyPem));
            await existing.Account();
            return existing.AccountKey.ToPem();
        }
        catch (AcmeException ex)
        {
            throw new InvalidOperationException(
                $"Registrazione account ACME fallita per {directoryUrl}: {ex.Message}", ex);
        }
    }

    public async Task<AcmeOrderCreated> CreateOrderAsync(
        string directoryUrl,
        string accountKeyPem,
        IReadOnlyList<string> domains,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (domains.Count == 0)
            throw new ArgumentException("Nessun dominio nell'ordine ACME.", nameof(domains));
        try
        {
            var acme = new AcmeContext(
                new Uri(directoryUrl), KeyFactory.FromPem(accountKeyPem));
            var order = await acme.NewOrder(domains.ToList());
            var orderUrl = order.Location.ToString();
            var key = KeyFactory.NewKey(KeyAlgorithm.RS256);
            var privateKeyPem = key.ToPem();

            var challenges = new List<AcmeChallengeInfo>(domains.Count);
            foreach (var domain in domains)
            {
                ct.ThrowIfCancellationRequested();
                var authz = await order.Authorization(domain);
                var dns = await authz.Dns();
                var txt = acme.AccountKey.DnsTxt(dns.Token);
                var baseDomain = domain.StartsWith("*.", StringComparison.Ordinal)
                    ? domain[2..]
                    : domain;
                challenges.Add(new AcmeChallengeInfo(
                    domain,
                    "Dns01",
                    dns.Token,
                    dns.KeyAuthz,
                    "_acme-challenge." + baseDomain,
                    txt));
            }

            return new AcmeOrderCreated(orderUrl, privateKeyPem, "RSA", challenges);
        }
        catch (AcmeException ex)
        {
            throw new InvalidOperationException(
                $"Creazione ordine ACME fallita per {string.Join(", ", domains)}: {ex.Message}",
                ex);
        }
    }

    public async Task<AcmeIssuedCertificate> ValidateAndIssueAsync(
        string directoryUrl,
        string accountKeyPem,
        string orderUrl,
        string privateKeyPem,
        IReadOnlyList<string> domains,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (domains.Count == 0)
            throw new ArgumentException("Nessun dominio nell'ordine ACME.", nameof(domains));
        try
        {
            var acme = new AcmeContext(
                new Uri(directoryUrl), KeyFactory.FromPem(accountKeyPem));
            var order = acme.Order(new Uri(orderUrl));

            foreach (var domain in domains)
            {
                ct.ThrowIfCancellationRequested();
                var authz = await order.Authorization(domain);
                var dns = await authz.Dns();
                var challenge = await dns.Validate();
                if (challenge.Status == ChallengeStatus.Invalid)
                    throw new InvalidOperationException(
                        $"Validazione ACME fallita per {domain}: " +
                        (challenge.Error?.Detail ?? "errore sconosciuto"));
            }

            // Ready is the steady state once every authorization is valid; Valid
            // is accepted in case the server already finalized the order.
            var deadline = DateTime.UtcNow.AddSeconds(
                Math.Max(1, options.Value.ValidationTimeoutSeconds));
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var resource = await order.Resource();
                if (resource.Status is OrderStatus.Ready or OrderStatus.Valid)
                    break;
                if (resource.Status == OrderStatus.Invalid)
                    throw new InvalidOperationException(
                        "Ordine ACME non valido: " +
                        (resource.Error?.ToString() ?? "errore sconosciuto"));
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException(
                        "Timeout in attesa della validazione ACME per " +
                        string.Join(", ", domains) + ".");
                await Task.Delay(PollDelay, ct);
            }

            var key = KeyFactory.FromPem(privateKeyPem);
            var chain = await order.Generate(
                new CsrInfo { CommonName = domains[0] }, key);
            var certificatePem = chain.ToPem();
            var leaf = X509Certificate2.CreateFromPem(certificatePem);
            var keyAlgorithm = CertificateProbe.KeyAlgorithmOf(leaf);
            return new AcmeIssuedCertificate(
                certificatePem,
                privateKeyPem,
                CertificateProbe.Clip(leaf.Subject, 500) ?? "",
                CertificateProbe.Clip(leaf.Issuer, 500) ?? "",
                CertificateProbe.Clip(leaf.SerialNumber, 100) ?? "",
                CertificateProbe.ThumbprintOf(leaf),
                CertificateProbe.DnsNames(leaf) ?? string.Join(",", domains),
                string.IsNullOrEmpty(keyAlgorithm) ? "RSA" : keyAlgorithm,
                leaf.NotBefore.ToUniversalTime(),
                leaf.NotAfter.ToUniversalTime());
        }
        catch (AcmeException ex)
        {
            throw new InvalidOperationException(
                $"Emissione certificato ACME fallita per {string.Join(", ", domains)}: " +
                ex.Message, ex);
        }
    }
}
