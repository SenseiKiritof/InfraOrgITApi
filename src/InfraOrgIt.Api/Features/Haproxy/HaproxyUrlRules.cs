using System.Net;
using System.Net.Sockets;
using InfraOrgIt.Api.BuildingBlocks.Validation;
using InfraOrgIt.Api.Infrastructure.Persistence.Entities;

namespace InfraOrgIt.Api.Features.Haproxy;

/// <summary>
/// URL rules for endpoints the API connects to: http(s) only, no credentials,
/// query or fragment. Direct transports must target the linked server, or the
/// caller must be SystemAdmin (SSRF override).
/// </summary>
public static class HaproxyUrlRules
{
    public static Uri Parse(string value, string field)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.Query.Length > 0 ||
            !string.IsNullOrEmpty(uri.Fragment))
            throw Guard.Unprocessable(
                $"{field} deve essere un URL http o https senza credenziali, query o frammenti.");
        return uri;
    }

    public static bool HostMatchesServer(Uri uri, Server server) =>
        Same(uri.Host, server.IpAddress) ||
        Same(uri.Host, server.Hostname) ||
        Same(uri.Host, server.PublicIpAddress);

    /// <summary>
    /// SshForward targets are reached from the managed server, so only the
    /// server itself or loopback are allowed.
    /// </summary>
    public static bool HostMatchesServerOrLoopback(Uri uri, Server server) =>
        HostMatchesServer(uri, server) || IsLoopback(uri.Host);

    public static bool HostMatchesServerOrLoopback(string host, Server server) =>
        Same(host, server.IpAddress) ||
        Same(host, server.Hostname) ||
        Same(host, server.PublicIpAddress) ||
        IsLoopback(host);

    public static bool AddressesMatchServer(
        IReadOnlyCollection<IPAddress> addresses, Server server)
    {
        var allowed = new List<IPAddress>();
        AddAddress(allowed, server.IpAddress);
        AddAddress(allowed, server.PublicIpAddress);
        return allowed.Count > 0 &&
               addresses.Any(address => allowed.Any(equal =>
                   NormalizeAddress(address).Equals(NormalizeAddress(equal))));
    }

    /// <summary>
    /// Direct transport connector: resolves the target and only connects when
    /// one of the addresses belongs to the linked server, which blocks DNS
    /// rebinding to an unrelated host.
    /// </summary>
    public static Func<SocketsHttpConnectionContext, CancellationToken,
        ValueTask<Stream>> DirectConnect(Server server) =>
        async (context, token) =>
        {
            var addresses = IPAddress.TryParse(
                context.DnsEndPoint.Host, out var literal)
                ? new[] { literal }
                : await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token);
            var allowed = addresses.FirstOrDefault(address =>
                AddressesMatchServer([address], server));
            if (allowed is null)
                throw new HttpRequestException(
                    "Il target Direct non risolve all'IP del server.");
            var socket = new Socket(
                allowed.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(
                    allowed, context.DnsEndPoint.Port, token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };

    public static bool IsLoopback(string host)
    {
        var normalized = Normalize(host);
        return string.Equals(normalized, "localhost",
                   StringComparison.OrdinalIgnoreCase) ||
               IPAddress.TryParse(normalized, out var address) &&
               IPAddress.IsLoopback(address);
    }

    private static void AddAddress(List<IPAddress> addresses, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            IPAddress.TryParse(Normalize(value), out var address))
            addresses.Add(address);
    }

    private static IPAddress NormalizeAddress(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool Same(string host, string? candidate) =>
        !string.IsNullOrWhiteSpace(candidate) &&
        string.Equals(Normalize(host), Normalize(candidate),
            StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string value) =>
        value.Trim().Trim('[', ']').TrimEnd('.');
}
