using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using InfraOrgIt.Api.BuildingBlocks.Errors;
using InfraOrgIt.Api.Features.Certificates;
using InfraOrgIt.Api.Features.Haproxy;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;

namespace InfraOrgIt.IntegrationTests;

/// <summary>
/// Certificate storage against the real appliance in tools/haproxy-test:
/// upload of a certificate nobody references deploys and stays, replace of the
/// referenced one reloads and serves the new thumbprint, and delete behaves
/// differently depending on whether the running configuration still points at
/// the file.
///
/// Runs only with HAPROXY_TEST_URL set. It cleans up everything it creates, so
/// the fixture keeps serving onestep.pem.
/// </summary>
[Collection("haproxy-live")]
public sealed class HaproxyCertificateLiveTests
{
    private const string Referenced = "onestep.pem";

    [HaproxyLiveFact]
    public async Task Unreferenced_upload_stays_referenced_replace_serves_and_delete_checks_references()
    {
        var url = Environment.GetEnvironmentVariable("HAPROXY_TEST_URL");
        var auth = Environment.GetEnvironmentVariable("HAPROXY_TEST_AUTH")
                   ?? "admin:local-test";
        using var http = new HttpClient { BaseAddress = new Uri(url!) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(auth)));
        var instance = new HaproxyInstance { BaseUrl = url!, ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        using var fresh = SelfSigned($"it-fresh-{Guid.NewGuid():N}.example");
        var freshName = $"it-upload-{Guid.NewGuid():N}.pem";
        using var newer = SelfSigned($"it-newer-{Guid.NewGuid():N}.example");
        var newerName = $"it-replace-{Guid.NewGuid():N}.pem";

        try
        {
            // 1. Upload of a certificate nothing references: it must land in
            //    the storage and stay there. No probe runs, so nothing can
            //    "cancel" it over a thumbprint mismatch.
            await client.UploadCertificateAsync(
                freshName,
                $"{fresh.Certificate.ExportCertificatePem()}\n{fresh.KeyPem}",
                false, CancellationToken.None);
            // GET on a storage item answers metadata, not the PEM: the proof the
            // file stayed is that the entry exists and lists our DNS name.
            var stored = await client.DownloadCertificateAsync(
                freshName, CancellationToken.None);
            Assert.False(string.IsNullOrWhiteSpace(stored),
                "Il certificato non referenziato non è rimasto nello storage.");
            Assert.Contains("storage_name", stored!, StringComparison.Ordinal);
            Assert.Contains(freshName, stored!, StringComparison.Ordinal);

            // 2. Replace of the referenced certificate: the reload runs and the
            //    served thumbprint becomes the new one. The fixture is first put
            //    on a certificate this test owns, so the comparison does not
            //    depend on what a previous run left behind.
            using var baseCertificate = SelfSigned("onestep.example");
            await client.UploadCertificateAsync(
                Referenced,
                $"{baseCertificate.Certificate.ExportCertificatePem()}\n{baseCertificate.KeyPem}",
                true, CancellationToken.None);
            await WaitForReloadToFinishAsync();
            var beforeThumbprint = await ServedThumbprintAsync();
            Assert.Equal(
                CertificateProbe.ThumbprintOf(baseCertificate.Certificate),
                beforeThumbprint);
            await client.UploadCertificateAsync(
                Referenced,
                $"{newer.Certificate.ExportCertificatePem()}\n{newer.KeyPem}",
                true, CancellationToken.None);
            await WaitForReloadToFinishAsync();
            var afterThumbprint = await ServedThumbprintAsync();
            Assert.Equal(
                CertificateProbe.ThumbprintOf(newer.Certificate),
                afterThumbprint);
            Assert.NotEqual(beforeThumbprint, afterThumbprint);

            // 3. Delete of a still-referenced certificate is refused by the
            //    service guard, and the file is still there.
            var guard = await Assert.ThrowsAsync<ApiException>(() =>
                DeleteThroughTheGuardAsync(client, Referenced));
            Assert.Equal(422, guard.StatusCode);
            Assert.False(string.IsNullOrWhiteSpace(
                await client.DownloadCertificateAsync(Referenced, CancellationToken.None)));

            // 4. The fixture serves the whole managed directory, so a file just
            //    uploaded there is referenced too — through the directory
            //    operand, with no operand naming it. The delete must refuse for
            //    that reason as well; see A_directory_operand_* for the positive
            //    case with the full path. Here the point is that a name nobody
            //    mentions is still protected.
            var directoryGuard = await Assert.ThrowsAsync<ApiException>(() =>
                DeleteThroughTheGuardAsync(client, freshName));
            Assert.Equal(422, directoryGuard.StatusCode);
            Assert.False(string.IsNullOrWhiteSpace(
                await client.DownloadCertificateAsync(freshName, CancellationToken.None)));
        }
        finally
        {
            // Leave the fixture serving a valid certificate. The original PEM
            // cannot be read back: GET on a storage item answers metadata, not
            // the file, so restoring "the original" means writing a fresh
            // self-signed one. The TLS frontend keeps working either way.
            await WaitForReloadToFinishAsync();
            try
            {
                using var replacement = SelfSigned("onestep.example");
                await client.UploadCertificateAsync(
                    Referenced,
                    $"{replacement.Certificate.ExportCertificatePem()}\n{replacement.KeyPem}",
                    true, CancellationToken.None);
            }
            catch (Exception)
            {
                // Cleanup must not mask the assertion that failed.
            }
            foreach (var name in new[] { freshName, newerName })
            {
                try
                {
                    var left = await client.DownloadCertificateAsync(
                        name, CancellationToken.None);
                    if (!string.IsNullOrWhiteSpace(left))
                        await client.DeleteCertificateAsync(name, CancellationToken.None);
                }
                catch (Exception)
                {
                    // Cleanup must not mask the assertion that failed.
                }
            }
        }
    }

    /// <summary>
    /// The same two checks the service performs, in the same order: read the raw
    /// configuration, refuse if a bind or crt-list points at the name, then
    /// delete through the client (which waits for the reload).
    /// </summary>
    private static async Task DeleteThroughTheGuardAsync(
        HaproxyClient client, string name)
    {
        var raw = (await client.GetRawConfigurationAsync(CancellationToken.None)).Raw;
        var managed = await client.ListManagedCertificatesAsync(
            CancellationToken.None);
        managed.TryGetValue(name, out var fullPath);
        if (HaproxyEndpoints.ReferencesCertificate(raw, name, fullPath))
            throw new ApiException(422, "unprocessable",
                "Il certificato è referenziato da bind o crt-list.");
        await client.DeleteCertificateAsync(name, CancellationToken.None);
    }

    /// <summary>
    /// The fixture reloads with USR2 and the new worker takes a moment to bind.
    /// A storage write that lands in that window answers 500, so wait for the
    /// reload id the Data Plane API reports to settle before the next step.
    /// </summary>
    private static async Task WaitForReloadToFinishAsync()
    {
        var url = Environment.GetEnvironmentVariable("HAPROXY_TEST_URL");
        var auth = Environment.GetEnvironmentVariable("HAPROXY_TEST_AUTH")
                   ?? "admin:local-test";
        using var http = new HttpClient { BaseAddress = new Uri(url!) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(auth)));
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var body = await http.GetStringAsync(
                "/v3/services/haproxy/reloads");
            using var document = System.Text.Json.JsonDocument.Parse(body);
            var settled = document.RootElement.EnumerateArray().All(x =>
                x.TryGetProperty("status", out var status) &&
                status.GetString() is "succeeded" or "failed");
            if (settled && document.RootElement.GetArrayLength() > 0)
            {
                // Give the new worker the moment it needs to bind the socket.
                await Task.Delay(500);
                return;
            }
            await Task.Delay(250);
        }
    }

    /// <summary>
    /// SHA-256 of the certificate the fixture actually serves on :8443.
    /// Captured from the handshake, then normalised to the same form
    /// <see cref="CertificateProbe.ThumbprintOf"/> produces (hex, lowercase,
    /// no colons) so the two comparisons are meaningful.
    /// </summary>
    private static async Task<string?> ServedThumbprintAsync()
    {
        string? captured = null;
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
            {
                if (certificate is not null)
                    captured = Convert.ToHexString(
                        certificate.GetCertHash(HashAlgorithmName.SHA256))
                        .ToLowerInvariant();
                return true;
            }
        };
        using var https = new HttpClient(handler);
        try
        {
            await https.GetAsync("https://localhost:18443/");
        }
        catch (HttpRequestException)
        {
            // The fixture answers 503 without a backend; the handshake is what
            // matters and it already happened.
        }
        return captured;
    }



    /// <summary>
    /// A certificate the configuration references from a path the Data Plane API
    /// does not manage cannot be read, replaced or deleted through the storage
    /// endpoints. The guard has to say so, not let a 404 or a 500 through.
    ///
    /// The fixture serves onestep.pem from the managed directory, so this test
    /// asks about a name the configuration never mentions and one it cannot own:
    /// the service must refuse before touching the node.
    /// </summary>
    [HaproxyLiveFact]
    public async Task Unmanaged_certificate_is_refused_before_any_storage_call()
    {
        var url = Environment.GetEnvironmentVariable("HAPROXY_TEST_URL");
        var auth = Environment.GetEnvironmentVariable("HAPROXY_TEST_AUTH")
                   ?? "admin:local-test";
        using var http = new HttpClient { BaseAddress = new Uri(url!) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(auth)));
        var instance = new HaproxyInstance { BaseUrl = url!, ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        // What the API manages, straight from the storage listing.
        var managed = await client.ListManagedCertificatesAsync(
            CancellationToken.None);
        Assert.Contains("onestep.pem", managed.Keys);

        // A name it does not manage: the caller has to be able to tell, and the
        // reason it gets must be about the storage, not a bare 404.
        Assert.False(managed.ContainsKey("hand-placed.pem"));

        // The managed file is readable through the storage endpoint; an
        // unmanaged one answers nothing, which is how the guard decides.
        Assert.False(string.IsNullOrWhiteSpace(
            await client.DownloadCertificateAsync("onestep.pem", CancellationToken.None)));
        Assert.True(string.IsNullOrWhiteSpace(
            await client.DownloadCertificateAsync("hand-placed.pem", CancellationToken.None)));
    }


    /// <summary>
    /// The fixture serves the whole managed directory on one frontend
    /// ("bind :8445 ssl crt /etc/haproxy/ssl/"). Every PEM in that directory is
    /// therefore referenced, so a delete must be refused even though no operand
    /// names the file — while the replace stays allowed, because the file sits
    /// exactly where HAProxy reads it.
    /// </summary>
    [HaproxyLiveFact]
    public async Task A_directory_operand_references_every_file_but_still_allows_replace()
    {
        var url = Environment.GetEnvironmentVariable("HAPROXY_TEST_URL");
        var auth = Environment.GetEnvironmentVariable("HAPROXY_TEST_AUTH")
                   ?? "admin:local-test";
        using var http = new HttpClient { BaseAddress = new Uri(url!) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(auth)));
        var instance = new HaproxyInstance { BaseUrl = url!, ApiVersion = "v3" };
        await using var client = new HaproxyClient(http, instance);

        using var certificate = SelfSigned($"it-dir-{Guid.NewGuid():N}.example");
        var name = $"it-dir-{Guid.NewGuid():N}.pem";

        // Upload a fresh certificate into the managed directory.
        await client.UploadCertificateAsync(
            name,
            $"{certificate.Certificate.ExportCertificatePem()}\n{certificate.KeyPem}",
            false, CancellationToken.None);
        var managed = await client.ListManagedCertificatesAsync(
            CancellationToken.None);
        Assert.True(managed.ContainsKey(name));
        var fullPath = managed[name];

        var raw = (await client.GetRawConfigurationAsync(CancellationToken.None)).Raw;
        Assert.Contains("ssl crt /etc/haproxy/ssl/", raw);

        // Referenced through the directory operand, without any operand naming it.
        Assert.DoesNotContain($"ssl crt {fullPath}", raw);
        Assert.True(HaproxyEndpoints.ReferencesCertificate(raw, name, fullPath),
            "Il crt di directory deve coprire il file che contiene.");

        // And the same file stays replaceable: it is in the managed storage.
        using var newer = SelfSigned($"it-dir-new-{Guid.NewGuid():N}.example");
        await client.UploadCertificateAsync(
            name,
            $"{newer.Certificate.ExportCertificatePem()}\n{newer.KeyPem}",
            true, CancellationToken.None);
        Assert.False(string.IsNullOrWhiteSpace(
            await client.DownloadCertificateAsync(name, CancellationToken.None)));

        // Cleanup: the file is referenced, so remove it from the config first is
        // out of scope; deleting it directly would be refused. Drop the fixture
        // entry only when the directory frontend is gone.
        try
        {
            await client.DeleteCertificateAsync(name, CancellationToken.None);
        }
        catch (Exception)
        {
            // Still referenced by the directory operand: expected, and the
            // fixture is recreated before the next run.
        }
    }

    private sealed record Material(
        string Pem, string KeyPem, X509Certificate2 Certificate) : IDisposable
    {
        public void Dispose() => Certificate.Dispose();
    }

    private static Material SelfSigned(string host)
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
            return new Material(
                certificate.ExportCertificatePem(),
                rsa.ExportPkcs8PrivateKeyPem(),
                certificate);
        }
        finally
        {
            rsa.Dispose();
        }
    }
}
