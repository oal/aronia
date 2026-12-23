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
    public async Task Development_names_dev_reset_when_a_schema_plan_is_refused_and_staging_does_not()
    {
        await using var host = await StartAsync();
        await Entries.DocsRootAsync(host);
        WithoutDocs(true);

        var staging = await Assert.ThrowsAsync<AroniaStartupException>(() => host.StartReplicaAsync(Staging));
        Assert.DoesNotContain("aronia dev --reset", staging.Message, StringComparison.Ordinal);

        var development = await Assert.ThrowsAsync<AroniaStartupException>(() => host.RestartAsync());
        Assert.Contains("In development, `aronia dev --reset` starts over with an empty database, losing all content, users, passkeys and tokens.", development.Message, StringComparison.Ordinal);
    }
}
