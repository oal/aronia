using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// What entries' views are built from, read for many entries at once (<see cref="IContentStore.GetEntryInputsAsync"/>): the
/// same rows as the reads of one entry give, in one round trip.
/// </summary>
public sealed class EntryInputsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Pages in each state that has rows of its own: published, edited, in a changeset, unpublished and never published.</summary>
    private static async Task<IReadOnlyList<Guid>> SeedAsync(AroniaTestHost host)
    {
        var home = await Routes.PageAsync(host, "home");
        var edited = await Routes.PageAsync(host, "edited", home);
        (await host.Authoring.PatchJson($"entries/{edited}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Shared" } })).Expect(HttpStatusCode.OK);
        var moved = await Routes.PageAsync(host, "moved", home);
        var changeset = await Cs.CreateAsync(host);
        (await host.Authoring.PatchJson($"entries/{moved}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["heading"] = "In a changeset" } })).Expect(HttpStatusCode.OK);
        (await Routes.MoveAsync(host, moved, new JsonObject { ["parent"] = edited, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        var unpublished = await Routes.PageAsync(host, "unpublished", home);
        (await host.Authoring.PostConfirmed($"entries/{unpublished}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
        var unplaced = await Entries.CreateAsync(host, Entries.LandingPage("unplaced", "Unplaced", "main", home));
        return [.. new[] { home, edited, moved, unpublished, unplaced }.Select(Guid.Parse)];
    }

    [Fact]
    public async Task Many_entries_are_read_as_one_by_one()
    {
        await using var host = await Routes.StartAsync();
        var ids = await SeedAsync(host);
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
        var content = session.Content;
        var inputs = await content.GetEntryInputsAsync([.. ids, Guid.NewGuid()], Ct);

        Assert.Equal(ids.Order(), inputs.Keys.Order());
        foreach (var id in ids)
        {
            var parts = await content.GetPartsAsync(id, Ct);
            var one = new EntryInputs((await content.GetEntryAsync(id, Ct))!, parts, await content.GetDraftsAsync(id, Ct),
                await content.GetVersionsAsync([.. parts.Select(p => p.PublishedVersionId).OfType<Guid>()], Ct),
                await content.GetLastVersionsAsync(id, [.. parts.Where(p => p.PublishedVersionId is null && p.FirstPublishedAt is not null).Select(p => p.Locale)], Ct),
                await content.GetPlacementAsync(id, Ct), await content.GetEntryChangesAsync(id, Ct))
            { Place = await content.GetDraftPlaceAsync(id, Ct) };
            Assert.Equal(Text(one), Text(inputs[id]));
        }
        // Each of the reads found something, or the comparison says nothing about it.
        Assert.Contains(inputs.Values, i => i.Drafts.Any(d => d.ChangesetId is null));
        Assert.Contains(inputs.Values, i => i.Drafts.Any(d => d.ChangesetId is not null));
        Assert.Contains(inputs.Values, i => i.Versions.Count > 0);
        Assert.Contains(inputs.Values, i => i.LastVersions.Count > 0);
        Assert.Contains(inputs.Values, i => i.Placement is not null);
        Assert.Contains(inputs.Values, i => i.Place is not null);
        Assert.Contains(inputs.Values, i => i.Changes.Count > 0);

        // The versions come in no order.
        static string Text(EntryInputs i) => JsonSerializer.Serialize(i with { Versions = [.. i.Versions.OrderBy(v => v.Id)], LastVersions = [.. i.LastVersions.OrderBy(v => v.Id)] });
    }

    [Fact]
    public async Task Many_entries_are_read_in_one_round_trip_after_the_writes_held_back()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; SQLite has none.");
        await using var host = await Routes.StartAsync();
        var ids = await SeedAsync(host);
        var unplaced = ids[^1];
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        await session.Content.GetEntryAsync(unplaced, Ct);
        Assert.Equal(1, await DerivedDraftRouteTests.RoundTripsAsync(host, async () => await session.Content.GetEntryInputsAsync(ids, Ct)));
        Assert.Equal(1, await DerivedDraftRouteTests.RoundTripsAsync(host, async () => await session.Content.GetEntryInputsAsync(ids, Ct, ["heading"], new DraftsOf(null))));

        // A write the session holds back is sent before the read, which sees it.
        session.Content.DeferWrites();
        await session.Content.SetDraftPlaceAsync(unplaced, ids[1], "zz", Ct);
        var after = await session.Content.GetEntryInputsAsync(ids, Ct);
        Assert.Equal((ids[1], "zz"), (after[unplaced].Place!.ParentId, after[unplaced].Place!.SortKey));
    }
}
