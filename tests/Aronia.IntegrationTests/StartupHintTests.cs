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

    [Fact]
    public async Task Development_puts_the_way_out_of_a_matched_list_step_before_dev_reset()
    {
        const string Hint = "Take [Matched] away again, or put it on a new field and move the content there, since turning it on for a list with content isn't possible yet.";
        EditedModel.Use(_ => { });
        await using var host = await EditedModel.StartAsync();
        EditedModel.Use(m => EditedModel.Field(m, "article", "sections")["matched"] = true);

        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => host.RestartAsync());

        Assert.Contains("Turn on [Matched] for 'article.sections'", refused.Message, StringComparison.Ordinal);
        Assert.Contains(Hint, refused.Message, StringComparison.Ordinal);
        Assert.Contains("aronia dev --reset", refused.Message, StringComparison.Ordinal);
        Assert.True(refused.Message.IndexOf(Hint, StringComparison.Ordinal) < refused.Message.IndexOf("aronia dev --reset", StringComparison.Ordinal),
            $"the step's own way out comes before --reset: {refused.Message}");
    }

    [Fact]
    public async Task Other_blocked_steps_keep_the_expand_contract_advice_beside_the_matched_list_hint()
    {
        const string Hint = "Take [Matched] away again, or put it on a new field and move the content there, since turning it on for a list with content isn't possible yet.";
        EditedModel.Use(_ => { });
        await using var host = await EditedModel.StartAsync();
        EditedModel.Use(m =>
        {
            EditedModel.Field(m, "article", "sections")["matched"] = true;
            var summary = EditedModel.Field(m, "article", "summary");
            summary["kind"] = "number";
            summary["format"] = "int32";
            summary["default"] = 0;
        });

        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => host.RestartAsync());

        Assert.Contains("Turn on [Matched] for 'article.sections'", refused.Message, StringComparison.Ordinal);
        Assert.Contains(Hint, refused.Message, StringComparison.Ordinal);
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
