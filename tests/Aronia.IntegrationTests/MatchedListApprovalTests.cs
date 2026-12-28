using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Email;
using Aronia.Identity;
using Aronia.Jobs;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>Rule 14 of matched lists (issue 826): a carried write counts as one edit of its changeset and drops its approval once; carrying into shared drafts drops no approval.</summary>
public sealed class MatchedListApprovalTests
{
    private const string Ola = "ola@example.com";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Rule_14_a_carried_write_counts_as_one_edit_and_drops_the_approval_once_and_shared_drafts_drop_none()
    {
        await using var initial = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
            }, listen: true);

        static JsonObject Input(string key, string label) => new()
        {
            ["key"] = key,
            ["type"] = "formInput",
            ["fields"] = new JsonObject { ["label"] = label, ["name"] = "inv" },
        };
        var created = (await initial.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Form", ["inputs"] = new JsonArray(Input("a", "A en")) },
        })).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await initial.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Skjema", ["inputs"] = new JsonArray(Input("a", "A nb")) },
        })).Expect(HttpStatusCode.Created);
        (await initial.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);

        await using var host = await initial.RestartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Approvals:Required"] = "true",
        });
        (await host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = Ola, ["name"] = "Ola", ["roles"] = new JsonArray("editor"),
        })).Expect(HttpStatusCode.Created);
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        var message = host.Services.GetRequiredService<DevelopmentEmailSender>().Sent.Last(m => m.To == Ola);
        var link = Regex.Match(message.Text, @"https?://\S+/auth/invitation\?token=\S+");
        Assert.True(link.Success, message.Text);
        using var browser = new SignInBrowser();
        await browser.RegisterPasskeyAsync(new Uri(link.Value), cancellationToken: Ct);
        var session = await browser.SessionTokenAsync(host.Address!, Ct);
        using var ola = host.CreateAuthoringClient((string)session["access_token"]!);

        // An approved changeset with one change; a carried write into it is one edit: the approval drops once.
        var changeset = await Cs.CreateAsync(host, "Approved edits");
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset, ["set"] = new JsonObject { ["title"] = "In the campaign" },
        })).Expect(HttpStatusCode.OK);
        var review = (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK).Json;
        (await ola.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = (string)review["contentHash"]! })).Expect(HttpStatusCode.OK);
        var carried = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset,
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }),
        })).Expect(HttpStatusCode.OK).Json;
        var other = Assert.Single(carried["otherLocales"]!.AsArray())!;
        Assert.Equal("nb", (string?)other["locale"]);
        var nbKeys = (await Cs.EntryAsync(host, id, changeset, "nb"))["fields"]!["inputs"]!.AsArray().Select(i => (string?)i!["key"]).ToArray();
        Assert.Equal(new string?[] { "a", "b" }, nbKeys);
        var edited = await Cs.GetAsync(host, changeset);
        Assert.Equal("in_review", (string?)edited["state"]);
        Assert.True((bool)edited["review"]!["approvalStale"]!);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'changeset.approvalDropped' AND changeset_id = $1", Guid.Parse(changeset)));

        // A carried write into the shared drafts doesn't touch an approved changeset's content or approval.
        var sharedChangeset = await Cs.CreateAsync(host, "Shared work");
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = sharedChangeset, ["set"] = new JsonObject { ["title"] = "Still here" },
        })).Expect(HttpStatusCode.OK);
        var secondReview = (await host.Authoring.PostJson($"changesets/{sharedChangeset}/request-review")).Expect(HttpStatusCode.OK).Json;
        (await ola.PostJson($"changesets/{sharedChangeset}/approve", new JsonObject { ["contentHash"] = (string)secondReview["contentHash"]! })).Expect(HttpStatusCode.OK);
        var shared = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en") }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("nb", (string?)Assert.Single(shared["otherLocales"]!.AsArray())!["locale"]);
        var stillApproved = await Cs.GetAsync(host, sharedChangeset);
        Assert.Equal("approved", (string?)stillApproved["state"]);
        Assert.True((bool)stillApproved["review"]!["approved"]!);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'changeset.approvalDropped' AND changeset_id = $1", Guid.Parse(sharedChangeset)));
    }
}
