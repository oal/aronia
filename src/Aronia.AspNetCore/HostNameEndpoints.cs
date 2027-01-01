using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;

namespace Aronia.AspNetCore;

/// <summary>
/// The host name an endpoint answers on (<see cref="EndpointHostNameExtensions.RequireHostName{TBuilder}"/>). An endpoint
/// answers on its last <c>HostNameMetadata</c> only. A name without a port matches any port; a name with a port matches
/// that port, or the request scheme's default port when the request's Host header names none. Names are compared
/// case-insensitively in their Unicode form, so an IDN name matches a request in either its ASCII or its Unicode form;
/// IPv6 addresses keep their brackets.
/// </summary>
internal sealed record HostNameMetadata(string Host, int? Port = null)
{
    private static readonly IdnMapping Idn = new();

    /// <summary>The host in its normalized form, which a Unicode and an ASCII IDN name share.</summary>
    public string NormalizedHost => Normalize(Host);

    /// <summary>Whether the request's host is this endpoint's host.</summary>
    public bool MatchesHost(HostString requested) =>
        string.Equals(NormalizedHost, Normalize(requested.Host), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the request's port is this endpoint's: a name without a port matches any port, and a name with one matches
    /// the request's explicit port, or the request scheme's default port when the Host header names none.
    /// </summary>
    public bool MatchesPort(HostString requested, string scheme) =>
        Port is null || Port == RequestedPort(requested, scheme);

    private static int? RequestedPort(HostString requested, string scheme)
    {
        if (requested.Port is { } port)
        {
            return port;
        }
        return scheme.ToLowerInvariant() switch
        {
            "http" => 80,
            "https" => 443,
            _ => null,
        };
    }

    private static string Normalize(string host)
    {
        var name = host.Trim().TrimEnd('.');
        if (name.Length == 0)
        {
            return name;
        }
        if (name[0] == '[' || IPAddress.TryParse(name, out _))
        {
            return IPAddress.TryParse(name.Trim('[', ']'), out var address)
                ? address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString()
                : name.ToLowerInvariant();
        }
        try
        {
            return Idn.GetUnicode(name);
        }
        catch (ArgumentException)
        {
            return name;
        }
    }
}

/// <summary>
/// Takes an endpoint out of routing on a host name other than the one it requires, so the next matching endpoint
/// answers. A name with a port wins over the same name without one.
/// </summary>
internal sealed class HostNamePolicy : MatcherPolicy, IEndpointSelectorPolicy
{
    public override int Order => -999;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) =>
        endpoints.Any(endpoint => endpoint.Metadata.GetMetadata<HostNameMetadata>() is not null);

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        var requested = httpContext.Request.Host;
        var scheme = httpContext.Request.Scheme;
        HashSet<string>? portSpecific = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            if (!candidates.IsValidCandidate(i)
                || candidates[i].Endpoint.Metadata.GetMetadata<HostNameMetadata>() is not { } required)
            {
                continue;
            }
            if (!required.MatchesHost(requested) || !required.MatchesPort(requested, scheme))
            {
                candidates.SetValidity(i, false);
                continue;
            }
            if (required.Port is not null)
            {
                portSpecific ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                portSpecific.Add(required.NormalizedHost);
            }
        }
        if (portSpecific is not null)
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                if (candidates.IsValidCandidate(i)
                    && candidates[i].Endpoint.Metadata.GetMetadata<HostNameMetadata>() is { Port: null } portless
                    && portSpecific.Contains(portless.NormalizedHost))
                {
                    candidates.SetValidity(i, false);
                }
            }
        }
        return Task.CompletedTask;
    }
}

/// <summary>Restricts an endpoint to one host name.</summary>
public static class EndpointHostNameExtensions
{
    /// <summary>
    /// Makes an endpoint answer on <paramref name="host"/> only (and <paramref name="port"/>, when given): a request on
    /// another host falls through to the next matching endpoint, such as the site's page route. It names one host per
    /// endpoint: a later call replaces an earlier one, as with ASP.NET Core's <c>RequireHost</c>. A host without a port
    /// matches any port; a host with one matches that port, or the request scheme's default port (80 for http, 443 for
    /// https) when the Host header names none, and wins over the same host without a port. IDN names match in their
    /// Unicode or their ASCII form; IPv6 addresses keep their brackets.
    /// </summary>
    public static TBuilder RequireHostName<TBuilder>(this TBuilder builder, string host, int? port = null) where TBuilder : IEndpointConventionBuilder
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "A host name's port is from 1 to 65535.");
        }
        return builder.WithMetadata(new HostNameMetadata(host, port));
    }
}
