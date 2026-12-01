using InfraOrgIt.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// Re-encrypts every stored private key with the current key-encryption key
/// (KEK). The KEK must live in a secret manager or KMS, never in versioned
/// files; rotating it is a configuration change and this pass covers the data
/// migration so no ciphertext stays on an older key version. Only counts and
/// entity ids are logged, never the keys or the plaintext. A second pass is
/// skipped while one is running.
/// </summary>
public sealed class CertificateKeyRewrapRunner(
    IServiceScopeFactory scopes,
    CertificateKeyCipher cipher,
    IOptions<CertificateOptions> options,
    ILogger<CertificateKeyRewrapRunner> logger)
{
    private int running;

    public async Task RunAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref running, 1) == 1) return;
        try
        {
            if (!cipher.CanEncrypt) return;
            var current = options.Value.CurrentKeyVersion;
            var rewrapped = 0;
            var skipped = 0;

            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InfraOrgItDbContext>();

            foreach (var key in await db.CertificateKeys
                         .Where(x => x.KeyVersion != current)
                         .ToListAsync(ct))
            {
                if (TryRewrap(key.KeyVersion, key.Ciphertext,
                        out var text, out var version))
                {
                    key.Ciphertext = text;
                    key.KeyVersion = version;
                    rewrapped++;
                }
                else
                {
                    skipped++;
                    logger.LogWarning(
                        "Rewrap della chiave privata {CertificateKeyId} saltato: KEK versione {Version} mancante o illeggibile",
                        key.Id, key.KeyVersion);
                }
            }

            foreach (var account in await db.AcmeAccounts
                         .Where(x => x.KeyVersion != current &&
                                     x.EncryptedAccountKey != "")
                         .ToListAsync(ct))
            {
                if (TryRewrap(account.KeyVersion, account.EncryptedAccountKey,
                        out var text, out var version))
                {
                    account.EncryptedAccountKey = text;
                    account.KeyVersion = version;
                    rewrapped++;
                }
                else
                {
                    skipped++;
                    logger.LogWarning(
                        "Rewrap dell'account ACME {AcmeAccountId} saltato: KEK versione {Version} mancante o illeggibile",
                        account.Id, account.KeyVersion);
                }
            }

            foreach (var order in await db.AcmeOrders
                         .Where(x => x.PrivateKeyKeyVersion != current &&
                                     x.EncryptedPrivateKey != null)
                         .ToListAsync(ct))
            {
                if (TryRewrap(order.PrivateKeyKeyVersion, order.EncryptedPrivateKey!,
                        out var text, out var version))
                {
                    order.EncryptedPrivateKey = text;
                    order.PrivateKeyKeyVersion = version;
                    rewrapped++;
                }
                else
                {
                    skipped++;
                    logger.LogWarning(
                        "Rewrap dell'ordine ACME {AcmeOrderId} saltato: KEK versione {Version} mancante o illeggibile",
                        order.Id, order.PrivateKeyKeyVersion);
                }
            }

            await db.SaveChangesAsync(ct);
            logger.LogInformation(
                "Rewrap chiavi: {Rewrapped} aggiornate, {Skipped} saltate alla versione {Current}",
                rewrapped, skipped, current);
        }
        finally
        {
            Interlocked.Exchange(ref running, 0);
        }
    }

    private bool TryRewrap(
        int oldVersion,
        string ciphertext,
        out string rewrapped,
        out int newVersion)
    {
        rewrapped = ciphertext;
        newVersion = oldVersion;
        if (!cipher.HasKey(oldVersion)) return false;
        try
        {
            var plaintext = cipher.Decrypt(ciphertext, oldVersion);
            (rewrapped, newVersion) = cipher.Encrypt(plaintext);
            return true;
        }
        catch (Exception)
        {
            // A ciphertext that cannot be decrypted is left untouched and
            // reported; the key material is never logged.
            return false;
        }
    }
}

/// <summary>One-shot rewrap of the stored keys after a key-ring rotation.</summary>
public sealed class CertificateKeyRewrapService(
    CertificateKeyRewrapRunner runner,
    IOptions<CertificateOptions> options,
    IHostEnvironment environment,
    ILogger<CertificateKeyRewrapService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.RewrapOnStartup ||
            environment.IsEnvironment("Testing")) return;

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            await runner.RunAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // host shutting down
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception,
                "Rewrap delle chiavi certificato non riuscito");
        }
    }
}
