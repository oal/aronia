using System.Net;
using Aronia.Webhooks;

namespace Aronia.Hosting;

/// <summary>
/// A connection this host makes that may go unencrypted: the setting that says so, and the host name it goes to. Never a whole URL
/// or connection string, which can hold a password.
/// </summary>
/// <param name="Setting">The configuration key, or what else names the setting.</param>
/// <param name="Host">The host name or address alone.</param>
/// <param name="SiteOnly">Whether a host that serves the site alone makes the connection too.</param>
public sealed record UnencryptedConnection(string Setting, string Host, bool SiteOnly = false)
{
    /// <summary>The connection to an http URL, or none when the URL isn't one.</summary>
    public static IEnumerable<UnencryptedConnection> OfUrl(string setting, string? url, bool siteOnly = false) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp ? [new(setting, uri.IdnHost, siteOnly)] : [];
}

/// <summary>
/// What a part of the host knows of its own unencrypted connections, wherever they go. At startup outside development the host warns
/// once of those that leave the private network (docs/spec/09-security.md#unencrypted-connections). A module that sends anything to an
/// address from configuration registers one.
/// </summary>
public interface IUnencryptedConnections
{
    IEnumerable<UnencryptedConnection> Find();
}

/// <summary>Whether a host name is one of a private network's, by the name alone: nothing is looked up.</summary>
public static class PrivateHosts
{
    private static readonly string[] Suffixes = [".localhost", ".local", ".internal", ".intranet", ".lan", ".home", ".corp", ".private", ".home.arpa", ".svc"];

    /// <summary>
    /// A private or loopback address, a name without a dot (<c>localhost</c>, a container's or a Kubernetes service's) or one under a suffix
    /// that isn't on the internet (<c>db.internal</c>, <c>cms.default.svc.cluster.local</c>).
    /// </summary>
    public static bool IsPrivate(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var name = host.Trim('[', ']').TrimEnd('.');
        return IPAddress.TryParse(name, out var address)
            ? !SafeHttp.IsPublic(address)
            : !name.Contains('.', StringComparison.Ordinal) || Suffixes.Any(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>The receivers of webhooks from configuration, which may be on http where private targets are allowed.</summary>
internal sealed class WebhookConnections(Webhooks.WebhookOptions options) : IUnencryptedConnections
{
    public IEnumerable<UnencryptedConnection> Find() => options.Endpoints.SelectMany(e => UnencryptedConnection.OfUrl($"Aronia:Webhooks:Endpoints:{e.Key}:Url", e.Value.Url));
}

/// <summary>The sources environment sync reads, with a token each.</summary>
internal sealed class SyncConnections(Sync.SyncOptions options) : IUnencryptedConnections
{
    public IEnumerable<UnencryptedConnection> Find() => options.Sources.SelectMany(s => UnencryptedConnection.OfUrl($"Aronia:Sync:Sources:{s.Key}:Url", s.Value.Url));
}
