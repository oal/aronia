using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Reading;
using Aronia.Testing;

namespace Aronia.TestStorage;

/// <summary>
/// Whether an address leads somewhere is answered two ways: by resolve, one at a time, and for many together
/// (<see cref="QueryEngine.LeadsSomewhereAsync"/>). Their answers must be the same.
/// </summary>
public static class LeadsSomewhere
{
    /// <summary>
    /// Asks both ways about every stored route's full path on a site (redirects and history included), a path below each and
    /// <paramref name="more"/>, each also with its letters percent-encoded and in another letter case, in no locale and in each, as somebody who isn't signed in. Returns how many lead somewhere, how many
    /// don't, and what differs.
    /// </summary>
    public static async Task<(int Somewhere, int Nowhere, IReadOnlyList<string> Differences)> CompareAsync(AroniaTestHost host, string site, params string[] more)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(more);
        var paths = new HashSet<string>(more, StringComparer.Ordinal);
        await using (var connection = await TestDb.OpenAsync(host).ConfigureAwait(false))
        {
            await using var command = connection.Command(
                "SELECT CASE WHEN a.id IS NULL THEN r.path WHEN a.path = '/' THEN '/' || r.path ELSE a.path || '/' || r.path END FROM aronia.routes r " +
                "LEFT JOIN aronia.routes a ON a.id = r.anchor_route_id AND r.kind IN ('canonical', 'fallback') WHERE r.site_id = $1", site);
            await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                paths.Add(reader.GetString(0));
                paths.Add(reader.GetString(0).TrimEnd('/') + "/nothing-here");
            }
        }
        // Each still encoded too: it is matched decoded; and in another letter case: a miss is looked up again lower-cased.
        paths.UnionWith([.. paths.Select(Encoded)]);
        paths.UnionWith([.. paths.Select(p => (Path: p, Upper: p.ToUpperInvariant())).Where(x => x.Path != x.Upper).Select(x => x.Upper)]);
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var scope = await host.Services.GetRequiredService<ReadScopes>().CreateAsync(new ReadRequest { Site = site }, CancellationToken.None).ConfigureAwait(false);
        var now = host.Clock.GetUtcNow();
        (string? Locale, string Path)[] addresses = [.. ((IEnumerable<string?>)[null, "xx", .. scope.Site.Locales]).SelectMany(l => paths.Select(p => (l, p)))];
        var together = await engine.LeadsSomewhereAsync(scope, addresses, now, CancellationToken.None).ConfigureAwait(false);
        var differences = new List<string>();
        for (var i = 0; i < addresses.Length; i++)
        {
            bool alone;
            try
            {
                var found = await engine.ResolveAsync(scope, addresses[i].Path, addresses[i].Locale, null as string, now, CancellationToken.None).ConfigureAwait(false);
                alone = found.Problem is null or { Code: ProblemCode.Unauthenticated or ProblemCode.Refused };
            }
            catch (ProblemException ex) when (ex.Problem.Code is ProblemCode.Usage)
            {
                alone = false;
            }
            if (together[i] != alone)
            {
                differences.Add(string.Create(CultureInfo.InvariantCulture, $"{addresses[i].Locale ?? "(any)"} {addresses[i].Path}: {alone} alone, {together[i]?.ToString() ?? "undecided"} together"));
            }
        }
        return (together.Count(t => t == true), together.Count(t => t == false), differences);
    }

    /// <summary>The path with its ASCII letters percent-encoded, which no route is stored as.</summary>
    private static string Encoded(string path) =>
        string.Concat(path.Select(c => char.IsAsciiLetter(c) ? string.Create(CultureInfo.InvariantCulture, $"%{(int)c:X2}") : c.ToString()));
}
