using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Hosting;
using Aronia.Media.NetVips;
using Aronia.Operations;
using Aronia.Razor.Tests.Site;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.Webhooks;

namespace Aronia.Razor.Tests;

public sealed class TemplateFailureTests
{
    private static readonly string Blobs = Path.Combine(Path.GetTempPath(), "aronia-razor-template-tests");

    /// <summary>A model of its own, with a manifest hash no other test uses.</summary>
    private sealed class OwnModel : IContentModel
    {
        private static readonly AsyncLocal<ContentModel?> Current = new();

        public static ContentModel Model => Current.Value ?? throw new InvalidOperationException("No model is selected.");

        public static IDisposable Unique()
        {
            var source = SiteModel.Model;
            var hash = "sha256:" + Guid.NewGuid().ToString("N");
            var manifest = JsonNode.Parse(source.ManifestJson)!.AsObject();
            manifest["hash"] = hash;
            Current.Value = new ContentModel(manifest.ToJsonString(), hash, source.Types, source.Sites);
            return new Reset();
        }

        private sealed class Reset : IDisposable
        {
            public void Dispose() => Current.Value = null;
        }
    }

    private static Task<AroniaTestHost> StartAsync(Action<RazorSiteOptions>? razor = null, Action<AroniaBuilder>? more = null) =>
        AroniaTestHost.StartAsync<OwnModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<HostsSite>().UseFileSystemBlobs(Blobs).UseNetVips().AddRazorSite<App>(o =>
            {
                o.Site = "main";
                razor?.Invoke(o);
            });
            more?.Invoke(cms);
        }, configuration: SiteHost.Public);

    [Fact]
    public async Task A_refused_template_is_not_kept()
    {
        using var _ = OwnModel.Unique();
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(o => o.ContentSecurity = new() { Scripts = ["https://a.example https://b.example"] }));
        Assert.Contains("isn't one source", refused.ToString(), StringComparison.Ordinal);

        await using var host = await StartAsync();
        Assert.NotEqual("", host.ConnectionString);
    }

    [Fact]
    public async Task A_template_failed_behind_a_barrier_is_not_kept()
    {
        using var _ = OwnModel.Unique();
        if (!SqliteTestStorage.Selected)
        {
            await AroniaPostgres.GetSharedAsync();
        }
        using var arrived = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var refused = Task.Run(() => StartAsync(more: cms =>
            cms.Services.AddSingleton<IAroniaStartupTask>(sp => new RefusedStartup(sp.GetRequiredService<IStorage>(), arrived, release))));
        Assert.True(arrived.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken), "The refused configuration didn't start.");

        var good1 = StartAsync();
        var good2 = StartAsync();
        release.Set();

        var error = await Assert.ThrowsAnyAsync<Exception>(() => refused);
        Assert.Contains("refused configuration", error.ToString(), StringComparison.Ordinal);
        var hosts = await Task.WhenAll(good1, good2);
        try
        {
            await using var db = await TestDb.OpenAsync(hosts[0]);
            Assert.Equal(0L, await db.NumberAsync(db.Of("SELECT count(*) FROM aronia.entries", "SELECT count(*) FROM entries")));
        }
        finally
        {
            foreach (var host in hosts)
            {
                await host.DisposeAsync();
            }
        }
    }

    private sealed class RefusedStartup(IStorage storage, ManualResetEventSlim arrived, ManualResetEventSlim release) : IAroniaStartupTask
    {
        public async Task RunAsync(CancellationToken cancellationToken)
        {
            await Task.Yield();
            arrived.Set();
            release.Wait(cancellationToken);
            await using (var session = await storage.BeginAsync(cancellationToken))
            {
                await session.Content.InsertEntryAsync(new EntryRow(Guid.CreateVersion7(), "story", null, "active", DateTimeOffset.UnixEpoch, Actor.System.ToRef(), 1), cancellationToken);
                await session.CommitAsync(cancellationToken);
            }
            throw new InvalidOperationException("A refused configuration.");
        }
    }
}
