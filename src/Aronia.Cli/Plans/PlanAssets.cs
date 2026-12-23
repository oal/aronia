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
    // path PlanFile checked stays inside the plan's folder (or the folder --files names) is ever uploaded.
    private sealed record LocalFile(string Path, string Relative);

    /// <summary>A file a plan names and the folder it was resolved inside: its full path and the path shown in messages, relative to that folder.</summary>
    internal sealed record LocalFileInfo(string Path, string Relative);

    /// <summary>A file the host refused as an upload, with the problem it answered.</summary>
    internal sealed record RefusedFile(string Path, string Relative, string Code, string Reason, string Message);

    private static readonly ConditionalWeakTable<JsonObject, LocalFile> LocalFiles = [];

    /// <summary>Marks <paramref name="value"/> as standing for the local file <paramref name="path"/> (already checked), inside <paramref name="folder"/>.</summary>
    public static JsonObject Local(JsonObject value, string path, string folder)
    {
        LocalFiles.AddOrUpdate(value, new LocalFile(path, Path.GetRelativePath(folder, path).Replace('\\', '/')));
        return value;
    }

    /// <summary>Whether <paramref name="node"/> is a value the CLI resolved from a file reference, and the file it names.</summary>
    public static bool TryLocal(JsonNode? node, out LocalFileInfo file)
    {
        if (node is JsonObject o && LocalFiles.TryGetValue(o, out var local))
        {
            file = new LocalFileInfo(local.Path, local.Relative);
            return true;
        }
        file = default!;
        return false;
    }

    public static async Task UploadAsync(Connection connection, JsonNode? node, CancellationToken cancellationToken)
    {
        var refused = await TryUploadAsync(connection, node, cancellationToken).ConfigureAwait(false);
        if (refused.Count > 0)
        {
            throw Refused(refused);
        }
    }

    /// <summary>
    /// Fills each local file's SHA-256 into the plan without uploading anything: <c>apply --check</c> sends these to
    /// <c>plans.check</c>, which checks the plan's shape without the blob being uploaded.
    /// </summary>
    public static async Task FillHashesAsync(JsonNode? node, CancellationToken cancellationToken)
    {
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var local in Find(node))
        {
            if (!LocalFiles.TryGetValue(local, out var file))
            {
                continue;
            }
            if (!hashes.TryGetValue(file.Path, out var sha))
            {
                await using var stream = File.OpenRead(file.Path);
                sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
                hashes[file.Path] = sha;
            }
            local["sha256"] = sha;
        }
    }

    /// <summary>Uploads every local file the plan names, collecting the ones the host refuses as uploads instead of stopping at the first.</summary>
    public static async Task<IReadOnlyList<RefusedFile>> TryUploadAsync(Connection connection, JsonNode? node, CancellationToken cancellationToken)
    {
        var uploaded = new Dictionary<string, string>(StringComparer.Ordinal);
        var refused = new List<RefusedFile>();
        var refusedPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asset in Find(node))
        {
            var file = LocalFiles.TryGetValue(asset, out var local) ? local : throw new InvalidOperationException("Not a local file.");
            if (refusedPaths.Contains(file.Path))
            {
                continue;
            }
            if (!uploaded.TryGetValue(file.Path, out var sha))
            {
                try
                {
                    sha = await EnsureUploadedAsync(connection, file.Path, cancellationToken).ConfigureAwait(false);
                }
                catch (CliProblemException e) when (IsFileRefusal(e.Problem))
                {
                    refusedPaths.Add(file.Path);
                    refused.Add(new RefusedFile(file.Path, file.Relative, e.Problem.Code, e.Problem.Reason, e.Problem.Message));
                    continue;
                }
                uploaded[file.Path] = sha;
            }
            asset["sha256"] = sha;
        }
        return refused;
    }

    /// <summary>
    /// Whether an upload failed because of the file itself (its bytes, type or size). A host that can't be reached or can't
    /// store files, a missing right or a rate limit is not a refusal of the file, and always stops the apply at once.
    /// </summary>
    private static bool IsFileRefusal(CliProblem problem) =>
        problem.Code == "usage" && problem.Reason is "badUpload" or "uploadTooLarge" or "imageTooLarge";

    /// <param name="refused">The files the host refused.</param>
    /// <param name="kept">With <c>--skip-refused-files</c>: the places in the plan (JSON Pointers) whose refused file can't be left out.</param>
    internal static CliProblemException Refused(IReadOnlyList<RefusedFile> refused, IReadOnlyList<string>? kept = null)
    {
        var named = string.Join("; ", refused.Take(10).Select(f => $"{f.Relative}: {f.Message}"));
        var more = refused.Count > 10 ? $"; and {refused.Count - 10} more" : "";
        var message = $"{refused.Count} of the plan's files {(refused.Count == 1 ? "was" : "were")} refused: {named}{more}";
        var details = new JsonObject
        {
            ["files"] = new JsonArray([.. refused.Select(f => (JsonNode)new JsonObject
            {
                ["path"] = f.Relative,
                ["reason"] = f.Reason,
                ["message"] = f.Message,
            })]),
        };
        string? hint = null;
        if (kept is { Count: > 0 })
        {
            details["notSkippable"] = new JsonArray([.. kept.Select(p => (JsonNode)p)]);
            hint = $"--skip-refused-files can't leave out the file at {string.Join(", ", kept.Take(10))}{(kept.Count > 10 ? $" and {kept.Count - 10} more places (details.notSkippable)" : "")}: " +
                "it leaves out optional fields and items of reference lists, not a required field, a new asset's own file or a part of a larger value. Replace the file, or take it out of the plan.";
        }
        return new CliProblemException(new CliProblem(refused[0].Code, refused[0].Reason, message, hint, Details: details));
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
