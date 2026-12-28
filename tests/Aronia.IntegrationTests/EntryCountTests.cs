using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Admin;
using Aronia.AspNetCore;
using Aronia.Content;
using Aronia.Identity;
using Aronia.Mcp;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Statistics;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>system.entryCount</c>: what <c>aronia dev</c> and <c>aronia seed --if-empty</c> read before seeding. A fresh database
/// is empty after startup; deleted entries, drafts, entries in a changeset, entries of other sites and entries the caller
/// cannot read all count.
/// </summary>
public sealed class EntryCountTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<EntryCountResult> CountAsync(HttpClient client)
    {
        var json = (await client.GetJson("system/entry-count")).Expect(HttpStatusCode.OK).Json;
        var entries = (long)json["entries"]!;
        var empty = (bool)json["empty"]!;
        Assert.Equal(entries == 0, empty);
        return new EntryCountResult(entries, empty);
    }

    [Fact]
    public async Task A_fresh_database_is_empty_and_a_deleted_entry_leaves_it_filled()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity().AddAdmin().AddMcp().AddStatistics());
        Assert.Equal(new EntryCountResult(0, true), await CountAsync(host.Authoring));

        var doomed = await Entries.CreateAndPublishAsync(host, Entries.Author("Doomed"));
        Assert.Equal(new EntryCountResult(1, false), await CountAsync(host.Authoring));
        (await host.Authoring.PostJson($"entries/{doomed}/delete")).Expect(HttpStatusCode.OK);
        Assert.Equal(new EntryCountResult(1, false), await CountAsync(host.Authoring));
        // The entry really is deleted: the Authoring API finds it only as a deleted entry.
        var deleted = await host.ExecuteAsync(new FindEntries { Deleted = true });
        Assert.Equal([Guid.Parse(doomed)], deleted.Items.Select(e => e.Id));
    }

    [Fact]
    public async Task Entry_count_includes_drafts_entries_in_changesets_other_sites_and_entries_the_caller_cannot_read()
    {
        const string Writer = "writer@example.com";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Writer}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Writer}:Site"] = "main",
            });

        // Only a shared draft: never published.
        var author = await Entries.CreateAsync(host, Entries.Author("Draft only"));
        // A draft in the other site, which the limited writer cannot read.
        var docs = await Entries.CreateAsync(host, Entries.Article("guide", "Guide", author));
        // An entry created in a changeset: it is in no shared view at all.
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Draft work" })).Id;
        await host.ExecuteAsync(new CreateEntry { Type = "author", Changeset = changeset, Fields = new JsonObject { ["name"] = "In a changeset" } });

        Assert.Equal(new EntryCountResult(3, false), await CountAsync(host.Authoring));

        using var writer = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Writer, "Writer", ["content:read", "content:write"], Ct));
        (await writer.GetJson($"entries/{docs}")).Expect(HttpStatusCode.NotFound);
        Assert.Equal(new EntryCountResult(3, false), await CountAsync(writer));
    }
}
