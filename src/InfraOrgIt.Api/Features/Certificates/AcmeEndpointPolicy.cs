using System.Net;
using System.Net.Sockets;
using InfraOrgIt.Api.BuildingBlocks.Validation;

namespace InfraOrgIt.Api.Features.Certificates;

/// <summary>
/// Guard on the URLs the ACME client talks to. Both must be absolute, HTTPS
/// unless explicitly allowed, carry no credentials and inside the configured
/// host allowlist when one is set. The directory URL may not point at a local
/// address unless explicitly allowed. Rejections are 422 so the caller sees a
/// validation error.
/// </summary>
public static class AcmeEndpointPolicy
{
    public static void EnsureDirectoryUrl(string? value, AcmeOptions options)
    {
        var uri = Parse(value, "directoryUrl");
        EnsureNoCredentials(uri, "directoryUrl");
        EnsureScheme(uri, "directoryUrl", options.AllowInsecureDirectory);
        if (!options.AllowLocalDirectory && IsLocalHost(uri.Host))
            throw Guard.Unprocessable(
                "L'host del campo directoryUrl non è consentito.");
        EnsureHost(uri, "directoryUrl", options.AllowedDirectoryHosts);
    }

    public static void EnsureWebhookUrl(string? value, AcmeOptions options)
    {
        var uri = Parse(value, "webhookUrl");
        EnsureNoCredentials(uri, "webhookUrl");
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

    private static void EnsureNoCredentials(Uri uri, string field)
    {
        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw Guard.Unprocessable(
                $"Il campo {field} non può contenere credenziali.");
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

    private static bool IsLocalHost(string host)
    {
        var value = host.Trim().TrimEnd('.');
        if (string.Equals(value, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        if (value.Length > 2 && value[0] == '[' && value[^1] == ']')
            value = value[1..^1];
        return IPAddress.TryParse(value, out var address) && IsLocalAddress(address);
    }

    private static bool IsLocalAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            return IsLocalAddress(address.MapToIPv4());
        if (IPAddress.IsLoopback(address)) return true;
        if (address.IsIPv6LinkLocal || address.IsIPv6Multicast) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.Equals(IPAddress.IPv6Any);

        var bytes = address.GetAddressBytes();
        // 0.0.0.0 unspecified, 169.254.0.0/16 link-local, 224.0.0.0/4 multicast.
        return bytes is [0, 0, 0, 0]
               || (bytes[0] == 169 && bytes[1] == 254)
               || bytes[0] is >= 224 and <= 239;
    }
}
