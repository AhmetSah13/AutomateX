using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace AutomateX.ExecutionService.Infrastructure.Actions;

public sealed class HttpActionOptions
{
    public const string Section = "HttpAction";

    /// <summary>Public hosts that workflows may call, over HTTPS only. Nothing is allowed by default.</summary>
    public List<string> AllowedHosts { get; init; } = [];

    /// <summary>host:port entries on the private network. Ignored outside the Development environment.</summary>
    public List<string> DevelopmentPrivateHosts { get; init; } = [];
}

public sealed class BlockedDestinationException(string message) : Exception(message);

/// <summary>
/// SSRF protection. The URL is checked before sending; addresses are checked while connecting, on the
/// exact addresses the socket will use, so a DNS answer that changes in between cannot bypass it.
/// </summary>
public sealed class DestinationPolicy(IOptions<HttpActionOptions> options, IHostEnvironment environment)
{
    /// <summary>Ranges that are never public. IPv6 is the reverse: only 2000::/3 can be.</summary>
    private static readonly IPNetwork[] NonPublicNetworks = Networks(
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
        "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15", "198.51.100.0/24",
        "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4",
        "168.63.129.16/32", // Azure platform endpoint: a public address that is internal in practice
        "2001::/23", "2001:db8::/32", "2002::/16"); // includes tunnels that embed IPv4 addresses

    private static readonly IPNetwork GlobalUnicastIpv6 = IPNetwork.Parse("2000::/3");

    private static readonly IPNetwork[] PrivateLans = Networks("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16");

    public void EnsureAllowed(Uri uri)
    {
        if (uri.UserInfo.Length > 0)
        {
            throw new BlockedDestinationException("URLs must not contain credentials.");
        }

        if (IsDevelopmentHost(uri.IdnHost, uri.Port) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return;
        }

        if (uri.Scheme != Uri.UriSchemeHttps || !options.Value.AllowedHosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase))
        {
            throw new BlockedDestinationException($"The destination '{uri.Scheme}://{uri.IdnHost}' is not allowed.");
        }
    }

    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var (host, port) = (context.DnsEndPoint.Host, context.DnsEndPoint.Port);
        var addresses = await Dns.GetHostAddressesAsync(host, ct);
        if (addresses.Length == 0 || !addresses.All(a => IsAddressAllowed(host, port, a)))
        {
            throw new BlockedDestinationException($"The destination '{host}' resolves to an address that is not allowed.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public bool IsAddressAllowed(string host, int port, IPAddress address)
    {
        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return IsPublic(normalized)
            || (IsDevelopmentHost(host, port) && PrivateLans.Any(n => n.Contains(normalized)));
    }

    private static bool IsPublic(IPAddress address) =>
        (address.AddressFamily == AddressFamily.InterNetwork || GlobalUnicastIpv6.Contains(address))
        && !NonPublicNetworks.Any(n => n.Contains(address));

    private bool IsDevelopmentHost(string host, int port) =>
        environment.IsDevelopment()
        && options.Value.DevelopmentPrivateHosts.Contains($"{host}:{port}", StringComparer.OrdinalIgnoreCase);

    private static IPNetwork[] Networks(params string[] ranges) => [.. ranges.Select(r => IPNetwork.Parse(r))];
}
