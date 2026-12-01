using InfraOrgIt.Api.BuildingBlocks.Validation;

namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// Guard on the URLs the ACME client talks to. Both must be absolute, HTTPS
/// unless explicitly allowed, and inside the configured host allowlist when one
/// is set. Rejections are 422 so the caller sees a validation error.
/// </summary>
public static class AcmeEndpointPolicy
{
    public static void EnsureDirectoryUrl(string? value, AcmeOptions options)
    {
        var uri = Parse(value, "directoryUrl");
        EnsureScheme(uri, "directoryUrl", options.AllowInsecureDirectory);
        EnsureHost(uri, "directoryUrl", options.AllowedDirectoryHosts);
    }

    public static void EnsureWebhookUrl(string? value, AcmeOptions options)
    {
        var uri = Parse(value, "webhookUrl");
        EnsureScheme(uri, "webhookUrl", options.AllowInsecureWebhook);
        EnsureHost(uri, "webhookUrl", options.AllowedWebhookHosts);
    }

    private static Uri Parse(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri))
            throw Guard.Unprocessable(
                $"Il campo {field} non è un URI assoluto.");
        return uri;
    }

    private static void EnsureScheme(Uri uri, string field, bool allowInsecure)
    {
        if (!allowInsecure && uri.Scheme != Uri.UriSchemeHttps)
            throw Guard.Unprocessable(
                $"Il campo {field} deve usare https.");
    }

    private static void EnsureHost(Uri uri, string field, string[] allowedHosts)
    {
        if (allowedHosts.Length == 0) return;
        var host = uri.Host;
        if (allowedHosts.Any(x =>
                string.Equals(x?.Trim(), host, StringComparison.OrdinalIgnoreCase)))
            return;
        throw Guard.Unprocessable(
            $"L'host del campo {field} non è tra quelli consentiti.");
    }
}
