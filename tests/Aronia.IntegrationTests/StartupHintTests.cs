using System.Net;
using System.Text.Json.Nodes;
using Aronia.Hosting;
using Aronia.TestModel;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>What startup says when the code's schema plan can't be applied.</summary>
public sealed class StartupHintTests
{
    private static readonly Dictionary<string, string?> Staging = new() { ["Aronia:Environment"] = "staging", ["Aronia:Authoring:DevelopmentToken"] = null };

    private static void WithoutDocs(bool without) =>
        EditedModel.Use(m =>
        {
            if (without)
            {
                var sites = m["sites"]!.AsArray();
                sites.Remove(sites.Single(s => (string?)s!["id"] == "docs"));
            }
        });

    private static Task<AroniaTestHost> StartAsync()
    {
        WithoutDocs(false);
        return AroniaTestHost.StartAsync<EditedModel>(cms =>
        {
            cms.AddSite<MainSite>();
            if (EditedModel.Site("docs") is not null)
            {
                cms.AddSite<DocsSite>();
            }
        });
    }

    private const string MatchedHint = "Ask the plan with the new model before deploying (dotnet Site.dll schema check, or schema.plan on a host running it): it names the entries whose languages differ. Align each entry's languages with entries.alignList (choosing the language whose items and order to keep) where the plan says they differ: first in the shared drafts, and once those are published in each changeset it names (with 'changeset'). A language that can't publish because a new item lacks a required text needs the text, or the item removed from every language. Then apply the plan again.";

    private static JsonObject Input(string key, string label) => new()
    {
        ["key"] = key,
        ["type"] = "formInput",
        ["fields"] = new JsonObject
        {
            ["label"] = label,
            ["name"] = "inv-" + key,
            ["options"] = new JsonArray(),
            ["choices"] = new JsonArray(),
            ["detail"] = null,
            ["extra"] = null,
            ["fixed"] = new JsonArray(),
            ["tag"] = null,
            ["fixedTag"] = null,
            ["shared"] = null,
            ["secret"] = null,
            ["legacy"] = null,
            ["fixedOptions"] = new JsonArray(),
        },
    };

    /// <summary>Starts with form.inputs unmatched and writes one form whose languages have different inputs, so turning [Matched] on is refused.</summary>
    private static async Task<AroniaTestHost> StartWithDifferingFormAsync()
    {
        EditedModel.Use(m => EditedModel.Field(m, "form", "inputs").Remove("matched"));
        var host = await EditedModel.StartAsync();
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form",
            ["locale"] = "en",
            ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Form",
                ["inputs"] = new JsonArray(Input("a", "A en"), Input("b", "B en")),
            },
        })).Expect(HttpStatusCode.Created);
        var id = (string)created.Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared",
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "nb",
            ["target"] = "shared",
            ["set"] = new JsonObject { ["inputs"] = new JsonArray(Input("a", "A nb"), Input("c", "C nb")) },
        })).Expect(HttpStatusCode.OK);
        return host;
    }

    [Fact]
    public async Task Development_puts_the_way_out_of_a_matched_list_step_before_dev_reset()
    {
        await using var host = await StartWithDifferingFormAsync();
        EditedModel.Use(m => EditedModel.Field(m, "form", "inputs")["matched"] = true);

        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => host.RestartAsync());

        Assert.Contains("Turn on [Matched] for 'form.inputs'", refused.Message, StringComparison.Ordinal);
        Assert.Contains(MatchedHint, refused.Message, StringComparison.Ordinal);
        Assert.Contains("aronia dev --reset", refused.Message, StringComparison.Ordinal);
        Assert.True(refused.Message.IndexOf(MatchedHint, StringComparison.Ordinal) < refused.Message.IndexOf("aronia dev --reset", StringComparison.Ordinal),
            $"the step's own way out comes before --reset: {refused.Message}");
    }

    [Fact]
    public async Task Other_blocked_steps_keep_the_expand_contract_advice_beside_the_matched_list_hint()
    {
        await using var host = await StartWithDifferingFormAsync();
        EditedModel.Use(m =>
        {
            EditedModel.Field(m, "form", "inputs")["matched"] = true;
            var summary = EditedModel.Field(m, "article", "summary");
            summary["kind"] = "number";
            summary["format"] = "int32";
            summary["default"] = 0;
        });

        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => host.RestartAsync());

        Assert.Contains("Turn on [Matched] for 'form.inputs'", refused.Message, StringComparison.Ordinal);
        Assert.Contains(MatchedHint, refused.Message, StringComparison.Ordinal);
        Assert.Contains("Revert those model changes, or follow expand/contract", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Development_names_dev_reset_when_a_schema_plan_is_refused_and_staging_does_not()
    {
        await using var host = await StartAsync();
        await Entries.DocsRootAsync(host);
        WithoutDocs(true);

        var staging = await Assert.ThrowsAsync<AroniaStartupException>(() => host.StartReplicaAsync(Staging));
        Assert.DoesNotContain("aronia dev --reset", staging.Message, StringComparison.Ordinal);

        var development = await Assert.ThrowsAsync<AroniaStartupException>(() => host.RestartAsync());
        Assert.Contains("If `aronia dev` runs this database, `aronia dev --reset` starts over, losing all content, users, passkeys and tokens.", development.Message, StringComparison.Ordinal);
    }
}
