using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;

namespace Aronia.AspNetCore;

/// <summary>
/// The host name an endpoint answers on (<see cref="EndpointHostNameExtensions.RequireHostName{TBuilder}"/>): a name
/// without a port matches any port. Names are compared case-insensitively in their Unicode form, so an IDN name matches
/// a request in either its ASCII or its Unicode form; IPv6 addresses keep their brackets.
/// </summary>
internal sealed record HostNameMetadata(string Host, int? Port = null)
{
    private static readonly IdnMapping Idn = new();

    /// <summary>Whether a request's host and port are this endpoint's.</summary>
    public bool Matches(HostString requested) =>
        (Port is null || Port == requested.Port)
        && string.Equals(Normalize(Host), Normalize(requested.Host), StringComparison.OrdinalIgnoreCase);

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

/// <summary>Takes an endpoint out of routing on a host name other than the one it requires, so the next matching endpoint answers.</summary>
internal sealed class HostNamePolicy : MatcherPolicy, IEndpointSelectorPolicy
{
    public override int Order => -999;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) =>
        endpoints.Any(endpoint => endpoint.Metadata.GetMetadata<HostNameMetadata>() is not null);

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            if (candidates.IsValidCandidate(i)
                && candidates[i].Endpoint.Metadata.GetMetadata<HostNameMetadata>() is { } required
                && !required.Matches(httpContext.Request.Host))
            {
                candidates.SetValidity(i, false);
            }
        }
        return Task.CompletedTask;
    }
}

/// <summary>Restricts an endpoint to a host name.</summary>
public static class EndpointHostNameExtensions
{
    /// <summary>
    /// Makes an endpoint answer on <paramref name="host"/> only (and <paramref name="port"/>, when given): a request on
    /// another host falls through to the next matching endpoint, such as the site's page route. A host without a port
    /// matches any port. IDN names match in their Unicode or their ASCII form.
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
