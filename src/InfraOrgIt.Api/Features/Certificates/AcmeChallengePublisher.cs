using System.Net.Http.Headers;
using System.Net.Http.Json;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;
using Microsoft.Extensions.Options;

namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// Publishes (and later removes) the DNS-01 TXT record of a challenge. The
/// manual publisher leaves the record to the operator; the webhook one forwards
/// it to an external DNS automation. No key material is ever sent.
/// </summary>
public interface IAcmeChallengePublisher
{
    Task PublishAsync(AcmeChallenge challenge, CancellationToken ct);

    Task CleanupAsync(AcmeChallenge challenge, CancellationToken ct);
}

public sealed class ManualAcmeChallengePublisher(
    ILogger<ManualAcmeChallengePublisher> logger) : IAcmeChallengePublisher
{
    public Task PublishAsync(AcmeChallenge challenge, CancellationToken ct)
    {
        logger.LogDebug(
            "Challenge ACME Dns01 per {Domain}: pubblicare il record TXT {RecordName} prima della validazione.",
            challenge.Domain, challenge.TxtRecordName);
        return Task.CompletedTask;
    }

    public Task CleanupAsync(AcmeChallenge challenge, CancellationToken ct)
    {
        logger.LogDebug(
            "Challenge ACME Dns01 per {Domain}: rimuovere il record TXT {RecordName}.",
            challenge.Domain, challenge.TxtRecordName);
        return Task.CompletedTask;
    }
}

public sealed class WebhookAcmeChallengePublisher(
    HttpClient http,
    IOptions<AcmeOptions> options,
    ILogger<WebhookAcmeChallengePublisher> logger) : IAcmeChallengePublisher
{
    public Task PublishAsync(AcmeChallenge challenge, CancellationToken ct) =>
        SendAsync("publish", challenge, ct);

    public Task CleanupAsync(AcmeChallenge challenge, CancellationToken ct) =>
        SendAsync("cleanup", challenge, ct);

    private async Task SendAsync(
        string action,
        AcmeChallenge challenge,
        CancellationToken ct)
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.WebhookUrl))
        {
            logger.LogDebug(
                "Webhook ACME non configurato: {Action} del challenge per {Domain} saltato.",
                action, challenge.Domain);
            return;
        }

        AcmeEndpointPolicy.EnsureWebhookUrl(settings.WebhookUrl, settings);

        using var request = new HttpRequestMessage(HttpMethod.Post, settings.WebhookUrl)
        {
            Content = JsonContent.Create(new
            {
                action,
                domain = challenge.Domain,
                recordName = challenge.TxtRecordName,
                value = challenge.TxtRecordValue
            })
        };
        if (!string.IsNullOrWhiteSpace(settings.WebhookToken))
            request.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", settings.WebhookToken);

        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Il webhook ACME ha risposto {(int)response.StatusCode} per {challenge.Domain}.");
    }
}
