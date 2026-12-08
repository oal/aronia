using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;

namespace Aronia.Cli.Plans;

/// <summary>
/// The files a plan names with <c>$asset</c> (docs/spec/08-agents.md#plans): before the plan is applied, each is hashed
/// and uploaded unless the host has its blob already (<c>uploads.get</c>), and the value becomes the blob's
/// <c>{ "sha256", "name" }</c>, which the domain core turns into an asset entry.
/// </summary>
internal static class PlanAssets
{
    /// <summary>
    /// A key plan input may not use: an earlier CLI marked local files with it, so a plan that writes it is refused
    /// rather than read as a path.
    /// </summary>
    public const string ReservedKey = "$localFile";

    // The values PlanFile resolved from a file reference, by object identity: a marker JSON input can't forge, so only a
    // path PlanFile checked stays inside the plan's folder is ever uploaded.
    private static readonly ConditionalWeakTable<JsonObject, string> LocalFiles = [];

    /// <summary>Marks <paramref name="value"/> as standing for the local file <paramref name="path"/> (already checked).</summary>
    public static JsonObject Local(JsonObject value, string path)
    {
        LocalFiles.AddOrUpdate(value, path);
        return value;
    }

    public static async Task UploadAsync(Connection connection, JsonNode? node, CancellationToken cancellationToken)
    {
        var uploaded = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var asset in Find(node))
        {
            var path = LocalFiles.TryGetValue(asset, out var local) ? local : throw new InvalidOperationException("Not a local file.");
            if (!uploaded.TryGetValue(path, out var sha))
            {
                sha = await EnsureUploadedAsync(connection, path, cancellationToken).ConfigureAwait(false);
                uploaded[path] = sha;
            }
            asset["sha256"] = sha;
        }
    }

    private static IEnumerable<JsonObject> Find(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o when LocalFiles.TryGetValue(o, out _):
                yield return o;
                break;
            case JsonObject o:
                foreach (var child in o.Select(p => p.Value).ToList())
                {
                    foreach (var found in Find(child))
                    {
                        yield return found;
                    }
                }
                break;
            case JsonArray a:
                foreach (var child in a.ToList())
                {
                    foreach (var found in Find(child))
                    {
                        yield return found;
                    }
                }
                break;
        }
    }

    /// <summary>Uploads a file unless the host has its bytes already; returns its SHA-256.</summary>
    public static async Task<string> EnsureUploadedAsync(Connection connection, string path, CancellationToken cancellationToken)
    {
        string sha;
        await using (var file = File.OpenRead(path))
        {
            sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
        }
        await connection.SignInAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The host finds the blob by the local file's hash even when it stored changed bytes (a location stripped);
            // what it stored is the blob to reference.
            var found = await connection.Client.SendAsync(HttpMethod.Get, HostClient.AuthoringBase + "uploads/" + sha, null, null, cancellationToken).ConfigureAwait(false);
            return (string?)found.Json?["sha256"] ?? sha;
        }
        catch (CliProblemException e) when (e.Problem.Code == "not_found")
        {
            // Not there yet: upload it.
        }
        var result = await connection.Client.UploadAsync(HostClient.AuthoringBase + "uploads", path, cancellationToken).ConfigureAwait(false);
        return (string?)result.Json?["blob"]?["sha256"] ?? throw new CliProblemException(new CliProblem("internal", "badResponse", "The upload's response has no blob."));
    }
}
