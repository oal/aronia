using System.Net;
using System.Net.Sockets;

namespace Aronia.Webhooks;

/// <summary>
/// Outbound HTTP that can't be turned against the host's own network (docs/spec/09-security.md#content-and-upload-safety):
/// the target's addresses are resolved and checked at connect time, the connection goes to the checked address (so a
/// DNS answer that changes between check and connect can't slip through), private, loopback, link-local, CGNAT,
/// multicast and reserved ranges are refused unless allowed, redirects are never followed, and no proxy is used.
/// </summary>
public static class SafeHttp
{
    /// <summary>A handler that connects only to addresses <see cref="IsPublic"/> allows (or to any, when <paramref name="allowPrivate"/>).</summary>
    public static SocketsHttpHandler CreateHandler(bool allowPrivate, TimeSpan connectTimeout) => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectTimeout = connectTimeout,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = async (context, cancellationToken) =>
        {
            var host = context.DnsEndPoint.Host;
            var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
            var allowed = addresses.Where(a => allowPrivate || IsPublic(a)).ToList();
            if (allowed.Count == 0)
            {
                throw new HttpRequestException($"{host} resolves only to private, loopback or reserved addresses, which webhooks may not reach.");
            }
            Exception? last = null;
            foreach (var address in allowed)
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (SocketException ex)
                {
                    socket.Dispose();
                    last = ex;
                }
            }
            throw new HttpRequestException($"Can't connect to {host}: {last?.Message}", last);
        },
    };

    private static ReadOnlySpan<byte> Nat64 => [0x00, 0x64, 0xff, 0x9b, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>Whether an address is on the public internet (not private, loopback, link-local, CGNAT, multicast, documentation or reserved).</summary>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Broadcast))
        {
            return false;
        }
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || (b[0] == 100 && b[1] >= 64 && b[1] <= 127) || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2)
                || (b[0] == 198 && b[1] is 18 or 19) || (b[0] == 198 && b[1] == 51 && b[2] == 100) || (b[0] == 203 && b[1] == 0 && b[2] == 113) || b[0] >= 224);
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // 64:ff9b::/96 (NAT64) stands for an IPv4 address, and 64:ff9b:1::/48 is a network's own.
            if (b.AsSpan(0, 12).SequenceEqual(Nat64))
            {
                return IsPublic(new IPAddress(b[12..16]));
            }
            // 2000::/3 is all of IPv6 that is routed on the internet. In it, 2001::/23 is for protocols (Teredo among them), 2002::/16
            // (6to4) stands for an IPv4 address behind a relay, and 2001:db8::/32 and 3fff::/20 are for documentation.
            return (b[0] & 0xe0) == 0x20
                && !(b[0] == 0x20 && b[1] == 0x01 && b[2] < 0x02)
                && !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8)
                && !(b[0] == 0x20 && b[1] == 0x02)
                && !(b[0] == 0x3f && b[1] == 0xff && b[2] < 0x10);
        }
        return false;
    }
}
