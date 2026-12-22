using System.Diagnostics;
using System.Text.Json.Serialization;
using Aronia.Media;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Sync;

/// <summary>
/// Fetches every file that still falls through to a sync source now, instead of the first time each is asked for
/// (docs/spec/11-dx-testing.md#environment-sync): what a site moved by sync does before its old host stops. One page of
/// blobs a call, in SHA-256 order from <c>after</c>; <c>aronia sync files</c> calls it until <c>more</c> is false.
/// </summary>
[Operation("sync.fetchFiles", Effect = Effect.Write, Scope = Scopes.ContentWrite, Permissions = [Operations.Access.Permissions.ContentWrite], Idempotent = true,
    Summary = "Fetch the files of pulled assets that still fall through to their sync source, a page a call: each is fetched from the source's Query API, checked by its SHA-256 and kept in this environment's blob store, after which it no longer falls through. Reports what it fetched, what was here already, what failed and how many are left; call it with after set to next until more is false (aronia sync files does). Run it again to retry what failed. Transforms aren't fetched: they are rendered here from the files.")]
[HttpEndpoint("POST", "sync/files")]
[OperationExample("Fetch the first page of files from any source", "{}")]
[OperationExample("The next page of files from the source old", """{ "source": "old", "after": "9f2c4e8a1b3d5f7092a4c6e8b0d2f4a6c8e0b2d4f6a8c0e2b4d6f8a0c2e4b6d8", "limit": 50 }""")]
[OperationReasons(UsageReason.NotSupported, NotFoundReason.SyncSource, UnavailableReason.RestoredDatabase)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FetchSyncFiles : IOperation<SyncFilesResult>
{
    /// <summary>Only files from this source (its name in <c>Aronia:Sync:Sources</c>); every source's when left out.</summary>
    public string? Source { get; init; }

    /// <summary>The previous page's <c>next</c>: the SHA-256 after which this page starts. The first page when left out.</summary>
    public string? After { get; init; }

    /// <summary>Files per page (default 20, at most 100). A page also ends once it has spent about 15 seconds fetching.</summary>
    [System.ComponentModel.DataAnnotations.Range(1, 100)]
    public int? Limit { get; init; }
}

/// <summary>What one page of <c>sync.fetchFiles</c> did.</summary>
/// <param name="Files">Each blob the page looked at, and what became of it.</param>
/// <param name="Left">
/// How many files still fall through after this page, from every source (the failed ones included): when it is 0, every file
/// this environment uses is here.
/// </param>
/// <param name="Next">Where the next page starts (<c>after</c>).</param>
/// <param name="More">Whether there may be more after <paramref name="Next"/>.</param>
public sealed record SyncFilesResult(IReadOnlyList<SyncFile> Files, long Left, string? Next, bool More)
{
    public bool DryRun { get; init; }
}

/// <summary>
/// A file a page looked at: the blob, the asset at the source that holds it, and its <c>outcome</c>: <c>fetched</c> (kept
/// here now), <c>present</c> (its bytes were here already, fetched on first use), <c>wouldFetch</c> (a dry run),
/// <c>removed</c> (nothing used it any more by the time it was fetched, so it went with its blob), or <c>failed</c>, with the
/// <c>reason</c>: <c>missing</c> (the source has no file for it), <c>mismatch</c> (the source answered other bytes),
/// <c>refused</c> (the file is restricted there and the source refused the token in <c>Aronia:Sync:Sources:{name}:Token</c>
/// the signed URL for it), <c>unreachable</c> (the source didn't answer in time) or <c>unknownSource</c> (the source it was
/// pulled from isn't configured here any more). Only files an asset here uses are looked at.
/// </summary>
public sealed record SyncFile(string Sha256, string? Source, Guid? Asset, string? Name, long Size, string Outcome, string? Reason = null);

/// <summary>
/// Fetches a page of files before <c>sync.fetchFiles</c>' transaction opens (<see cref="IOperationPreparer"/>): it reads the
/// page in a short read of its own and asks the sources with no connection or lock held. The handler then writes only what
/// came of it.
/// </summary>
internal sealed class FetchSyncFilesPreparer(SyncOptions options, IBlobFallthrough fallthrough, IBlobStore? store = null, Hosting.EnvironmentState? environment = null)
    : IOperationPreparer
{
    /// <summary>How long a page fetches before it stops starting new fetches (one already started may take Aronia:Sync:Timeout).</summary>
    internal static TimeSpan Budget { get; set; } = TimeSpan.FromSeconds(15);

    public string Operation => "sync.fetchFiles";

    public async ValueTask<object?> PrepareAsync(object input, PreparationContext context, CancellationToken cancellationToken) =>
        await PrepareAsync((FetchSyncFiles)input, context.Storage, context.DryRun, cancellationToken).ConfigureAwait(false);

    public async ValueTask<FetchedPage> PrepareAsync(FetchSyncFiles op, IStorage storage, bool dryRun, CancellationToken ct)
    {
        if (store is null)
        {
            throw Fail.Usage(UsageReason.NotSupported, "This host has no blob store, so it keeps no files.", "Configure a blob store (UseFileSystemBlobs, S3 or Azure).");
        }
        if (op.Source is { } named && !Configured(named))
        {
            throw Fail.NotFound(NotFoundReason.SyncSource, $"There is no sync source '{named}' (with a URL) on this host.",
                $"Name one of Aronia:Sync:Sources ({string.Join(", ", options.Sources.Keys.DefaultIfEmpty("none"))}), or leave source out for every source's files.");
        }
        if (environment is not null)
        {
            await environment.EnsureOutboundAsync("fetching files from a sync source", ct).ConfigureAwait(false);
        }
        var limit = Math.Clamp(op.Limit ?? 20, 1, 100);
        IReadOnlyList<BlobRow> rows;
        await using (var session = await storage.BeginReadAsync(ct).ConfigureAwait(false))
        {
            rows = await session.Platform.ListFallthroughBlobsAsync(op.Source, op.After ?? "", limit, ct).ConfigureAwait(false);
        }
        var files = new List<SyncFile>(rows.Count);
        var kept = new List<BlobRow>();
        var clock = Stopwatch.StartNew();
        var next = op.After;
        var stopped = false;
        foreach (var row in rows)
        {
            if (files.Count > 0 && clock.Elapsed > Budget)
            {
                stopped = true;
                break;
            }
            next = row.Sha256;
            var from = row.Metadata["fallthrough"] as System.Text.Json.Nodes.JsonObject;
            var source = (string?)from?["source"];
            var file = new SyncFile(row.Sha256, source, Guid.TryParse((string?)from?["asset"], out var asset) ? asset : null, (string?)from?["name"], row.Size, "");
            if (await store.ExistsAsync(row.StorageKey, ct).ConfigureAwait(false))
            {
                files.Add(file with { Outcome = "present" });
                kept.Add(row);
            }
            else if (source is null || !Configured(source))
            {
                files.Add(file with { Outcome = "failed", Reason = "unknownSource" });
            }
            else if (dryRun)
            {
                files.Add(file with { Outcome = "wouldFetch" });
            }
            else
            {
                var fetched = await fallthrough.FetchAsync(row, ct).ConfigureAwait(false);
                if (fetched == BlobFetch.Fetched)
                {
                    files.Add(file with { Outcome = "fetched" });
                    kept.Add(row);
                    continue;
                }
                if (fetched == BlobFetch.Restored)
                {
                    // Found restored since the check above (the identity read again): nothing more is fetched.
                    await environment!.EnsureOutboundAsync("fetching files from a sync source", ct).ConfigureAwait(false);
                }
                files.Add(file with
                {
                    Outcome = "failed",
                    Reason = fetched switch
                    {
                        BlobFetch.Missing => "missing",
                        BlobFetch.Mismatch => "mismatch",
                        BlobFetch.Refused => "refused",
                        BlobFetch.NotRecorded => "unknownSource",
                        _ => "unreachable",
                    },
                });
            }
        }
        return new FetchedPage(files, kept, next, stopped || rows.Count == limit);
    }

    private bool Configured(string source) => options.Sources.TryGetValue(source, out var configured) && configured.Url is { Length: > 0 };
}

/// <summary>What <see cref="FetchSyncFilesPreparer"/> did: the page's files, the rows whose bytes are here now, where it stopped.</summary>
internal sealed record FetchedPage(List<SyncFile> Files, List<BlobRow> Kept, string? Next, bool More);

internal sealed class FetchSyncFilesHandler : IOperationHandler<FetchSyncFiles, SyncFilesResult>
{
    public async ValueTask<SyncFilesResult> Handle(FetchSyncFiles op, OperationContext ctx, CancellationToken ct)
    {
        // Prepared by the executor before this transaction, never here: no source is asked while it is open.
        var page = ctx.Prepared as FetchedPage
            ?? throw new InvalidOperationException("sync.fetchFiles ran without its preparation step (FetchSyncFilesPreparer), which fetches before the transaction opens.");
        var files = page.Files;
        foreach (var row in page.Kept)
        {
            // A file that is here is an upload as far as the collector goes: its grace period starts over, and the row stays
            // locked until this commits. So the row outlives any other host's fetch of the same file, which without the marker
            // the collector would no longer wait for. If the collector removed the blob meanwhile, no row names the file: it goes too.
            if (!await ctx.Platform.TouchBlobAsync(row.Sha256, row.StorageKey, ctx.Now, ct).ConfigureAwait(false))
            {
                await ctx.Platform.AddRemovedFileAsync(row.Sha256, row.StorageKey, ctx.Now, ct).ConfigureAwait(false);
                var at = files.FindIndex(f => f.Sha256 == row.Sha256);
                files[at] = files[at] with { Outcome = "removed" };
                continue;
            }
            // The bytes are here under the row's key: the blob no longer falls through.
            await ctx.Platform.ForgetFallthroughAsync(row.Sha256, row.StorageKey, ct).ConfigureAwait(false);
        }
        var left = await ctx.Platform.CountFallthroughBlobsAsync(ct).ConfigureAwait(false);
        return new SyncFilesResult(files, left, page.Next, page.More) { DryRun = ctx.DryRun };
    }
}
