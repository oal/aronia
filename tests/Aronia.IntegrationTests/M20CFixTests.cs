using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Media;
using Aronia.Media.NetVips;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// The fixes from M20-C's verification, made in M20-D (docs/spec/09-security.md, "Verification fixes (M20-D)"): each
/// test failed before its fix.
/// </summary>
public sealed class M20CFixTests : IDisposable
{
    private readonly string _blobs = Directory.CreateTempSubdirectory("aronia-blobs-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_blobs, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A URL made just after the hour turned on one host (the CMS's) was refused by another whose clock was a moment
    /// behind (a site-only host, a replica): its expiry reached past what a URL made "now" there could. The check allows
    /// a few minutes of skew; the URL still dies at its expiry, so the bound stays two hours.
    /// </summary>
    [Fact]
    public void A_url_made_just_after_the_hour_verifies_on_a_host_whose_clock_is_a_little_behind()
    {
        var key = RandomNumberGenerator();
        var asset = Guid.CreateVersion7();
        var sha = new string('a', 64);
        var hour = new DateTimeOffset(2027, 3, 1, 10, 0, 0, TimeSpan.Zero);
        var made = hour + TimeSpan.FromMilliseconds(200);
        var value = RestrictedAssets.Sign(key, asset, sha, RestrictedAssets.ExpiryFor(made));
        Assert.True(RestrictedAssets.Verify(key, asset, sha, value, made - TimeSpan.FromSeconds(3)));
        Assert.True(RestrictedAssets.Verify(key, asset, sha, value, made));
        // Still dead at its expiry, and an expiry further out than the skew allows is refused.
        Assert.False(RestrictedAssets.Verify(key, asset, sha, value, hour + TimeSpan.FromHours(2)));
        var stretched = RestrictedAssets.Sign(key, asset, sha, RestrictedAssets.ExpiryFor(made) + TimeSpan.FromHours(1));
        Assert.False(RestrictedAssets.Verify(key, asset, sha, stretched, made));
    }

    [Fact]
    public void A_transform_signature_over_256_bytes_matches_the_old_encoding()
    {
        var key = Encoding.ASCII.GetBytes("0123456789abcdef0123456789abcdef");
        var asset = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");
        var query = new Dictionary<string, string> { ["v"] = "0123456789ab", ["pad"] = new string('x', 300) };
        Assert.Equal("CaKKfcCs7duklShSmcOQbA", ImageTransform.Sign(key, asset, query));
    }

    private static byte[] RandomNumberGenerator() => System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    /// <summary>
    /// A database restored into another environment (production's into staging) carries the media signing key, so a URL a
    /// staging reader was given worked on production, and the other way round. The key restricted URLs are signed with is
    /// bound to the host's environment name now: each environment's URLs work only there.
    /// </summary>
    [Fact]
    public async Task A_restored_copy_signs_urls_its_source_refuses()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips());
        var sha = (string)(await MediaTests.UploadAsync(host, Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF\n"), "Plan.pdf", "application/pdf"))
            .Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
        var file = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "file", ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["title"] = "Plan" },
        });
        (await host.Authoring.PostJson($"entries/{file}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        var token = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Front end", ["site"] = "main", ["groups"] = new JsonArray("members"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        Action<HttpRequestMessage> member = r =>
        {
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            r.Headers.TryAddWithoutValidation("Aronia-Visitor-Groups", "members");
        };
        var here = (string)(await host.Query.GetJson($"entries/{file}?site=main", member)).Expect(HttpStatusCode.OK).Json["fields"]!["blob"]!["url"]!;

        // The same database under another environment's name: a restored copy.
        await using var staging = await host.StartReplicaAsync(new Dictionary<string, string?> { ["Aronia:EnvironmentName"] = "staging" });
        var there = (string)(await staging.Query.GetJson($"entries/{file}?site=main", member)).Expect(HttpStatusCode.OK).Json["fields"]!["blob"]!["url"]!;
        Assert.Equal(HttpStatusCode.OK, (await staging.Query.GetAsync(new Uri(there, UriKind.RelativeOrAbsolute), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Query.GetAsync(new Uri(here, UriKind.RelativeOrAbsolute), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Query.GetAsync(new Uri(there, UriKind.RelativeOrAbsolute), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staging.Query.GetAsync(new Uri(here, UriKind.RelativeOrAbsolute), Ct)).StatusCode);
    }
}
