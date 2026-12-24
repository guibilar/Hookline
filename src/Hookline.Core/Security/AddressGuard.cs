using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace Hookline.Core.Security;

public interface IHostResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct);
}

public sealed class DnsHostResolver : IHostResolver
{
    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Dns.GetHostAddressesAsync(host, ct);
}

public sealed class BlockedAddressException(string host) : Exception($"The host '{host}' has a blocked address.");

/// <summary>
/// Stops requests to internal networks (SSRF). The check is at connection time, on the address that the socket uses.
/// A check only when the endpoint is saved is not sufficient: the DNS answer can change after it (DNS rebinding).
/// </summary>
public sealed class AddressGuard(IHostResolver resolver, IOptions<HooklineOptions> options)
{
    private static readonly IPNetwork[] BlockedV4 =
    [
        IPNetwork.Parse("0.0.0.0/8"), IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("169.254.0.0/16"), IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"), IPNetwork.Parse("192.0.2.0/24"), IPNetwork.Parse("192.88.99.0/24"),
        IPNetwork.Parse("192.168.0.0/16"), IPNetwork.Parse("198.18.0.0/15"), IPNetwork.Parse("198.51.100.0/24"),
        IPNetwork.Parse("203.0.113.0/24"), IPNetwork.Parse("224.0.0.0/4"), IPNetwork.Parse("240.0.0.0/4"),
        // Azure uses this public address for its internal services.
        IPNetwork.Parse("168.63.129.16/32"),
    ];

    // For IPv6, only the global range is permitted, without the parts that contain or tunnel other addresses.
    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] BlockedV6 =
        [IPNetwork.Parse("2001::/23"), IPNetwork.Parse("2001:db8::/32"), IPNetwork.Parse("2002::/16"), IPNetwork.Parse("3fff::/20")];

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.AddressFamily == AddressFamily.InterNetwork
            ? !BlockedV4.Any(n => n.Contains(address))
            : GlobalV6.Contains(address) && !BlockedV6.Any(n => n.Contains(address));
    }

    /// <summary>Returns the problem with the URL of an endpoint, or null. It gives early feedback; it is not the protection.</summary>
    public string? CheckUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
            return "The URL must be an absolute http or https URL.";
        if (options.Value.RequireHttps && uri.Scheme != "https") return "The URL must use https.";
        if (uri.UserInfo.Length > 0) return "The URL must not contain a user name or a password.";
        if (IPAddress.TryParse(uri.DnsSafeHost, out var ip) && !IsPublic(ip) && !IsAllowedHost(uri.DnsSafeHost))
            return "The URL must not use a private address.";
        return null;
    }

    public async ValueTask<Stream> ConnectAsync(DnsEndPoint target, CancellationToken ct)
    {
        var addresses = await resolver.ResolveAsync(target.Host, ct);
        if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
        // One blocked address blocks the host: a mixed answer is a usual sign of an attack.
        if (!IsAllowedHost(target.Host) && !addresses.All(IsPublic)) throw new BlockedAddressException(target.Host);

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, target.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private bool IsAllowedHost(string host) =>
        options.Value.AllowedPrivateHosts.Contains(host, StringComparer.OrdinalIgnoreCase);
}
