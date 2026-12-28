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
/// <c>system.hasEntries</c>: what <c>aronia dev</c> and <c>aronia seed --if-empty</c> read before seeding. It says only
/// whether any entry exists, whatever the caller may read.
/// </summary>
public sealed class HasEntriesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<bool> HasEntriesAsync(HttpClient client)
    {
        var json = (await client.GetJson("system/has-entries")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["hasEntries"], json.Select(pair => pair.Key));
        return (bool)json["hasEntries"]!;
    }

    [Fact]
    public async Task A_fresh_database_has_no_entries_and_a_deleted_entry_counts()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity().AddAdmin().AddMcp().AddStatistics());
        Assert.False(await HasEntriesAsync(host.Authoring));

        var doomed = await Entries.CreateAndPublishAsync(host, Entries.Author("Doomed"));
        Assert.True(await HasEntriesAsync(host.Authoring));
        (await host.Authoring.PostJson($"entries/{doomed}/delete")).Expect(HttpStatusCode.OK);
        Assert.True(await HasEntriesAsync(host.Authoring));
        // The entry really is deleted: the Authoring API finds it only as a deleted entry.
        var deleted = await host.ExecuteAsync(new FindEntries { Deleted = true });
        Assert.Equal([Guid.Parse(doomed)], deleted.Items.Select(e => e.Id));
    }

    [Fact]
    public async Task An_entry_only_in_a_draft_counts_for_a_limited_caller_and_the_answer_has_only_hasEntries()
    {
        const string Writer = "writer@example.com";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Writer}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Writer}:Site"] = "main",
            });
        using var writer = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Writer, "Writer", ["content:read", "content:write"], Ct));
        Assert.False(await HasEntriesAsync(writer));

        // Only a shared draft: never published.
        await Entries.CreateAsync(host, Entries.Author("Draft only"));
        Assert.True(await HasEntriesAsync(writer));
    }

    [Fact]
    public async Task An_entry_only_in_a_changeset_counts_for_a_limited_caller()
    {
        const string Writer = "writer@example.com";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Writer}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Writer}:Site"] = "main",
            });
        using var writer = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Writer, "Writer", ["content:read", "content:write"], Ct));
        Assert.False(await HasEntriesAsync(writer));

        // An entry created in a changeset: it is in no shared view at all.
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Draft work" })).Id;
        await host.ExecuteAsync(new CreateEntry { Type = "author", Changeset = changeset, Fields = new JsonObject { ["name"] = "In a changeset" } });
        Assert.True(await HasEntriesAsync(writer));
    }

    [Fact]
    public async Task A_token_limited_to_one_site_gets_true_for_an_entry_only_on_another_site()
    {
        const string Writer = "writer@example.com";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Writer}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Writer}:Site"] = "main",
            });
        using var mainWriter = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Writer, "Writer", ["content:read", "content:write"], Ct));
        Assert.False(await HasEntriesAsync(mainWriter));

        // A page on the other site alone, which the limited writer cannot read.
        var docs = await Entries.CreateAsync(host, Entries.LandingPage("guide", "Guide", site: "docs"));
        (await mainWriter.GetJson($"entries/{docs}")).Expect(HttpStatusCode.NotFound);
        var answer = (await mainWriter.GetJson("system/has-entries")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["hasEntries"], answer.Select(pair => pair.Key));
        Assert.True((bool)answer["hasEntries"]!);
    }
}
