using System.Buffers.Binary;
using System.Globalization;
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
/// Signed upload links (docs/spec/06-api.md, 09-security.md): uploads.link gives a short-lived address for one uploaded
/// blob that a media element can load without a bearer token, and the content endpoint answers it with the file, range
/// requests and HEAD. The signature is checked before any row is read; the link lasts until the end of the next hour.
/// </summary>
public sealed class UploadLinkTests : IDisposable
{
    private readonly string _blobs = Directory.CreateTempSubdirectory("aronia-upload-links-").FullName;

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

    private Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips());

    /// <summary>A WAV file of <paramref name="length"/> bytes: RIFF/WAVE, sniffed as audio/wav.</summary>
    private static byte[] Wav(int length)
    {
        var bytes = new byte[length];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), length - 8);
        "WAVE"u8.CopyTo(bytes.AsSpan(8));
        for (var i = 12; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(i % 251);
        }
        return bytes;
    }

    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj << /Type /Catalog >> endobj\ntrailer << /Root 1 0 R >>\n%%EOF\n");

    private static async Task<string> UploadAsync(AroniaTestHost host, byte[] bytes, string name, string mediaType)
    {
        var answer = await MediaTests.UploadAsync(host, bytes, name, mediaType);
        return (string)answer.Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
    }

    private static async Task<string> LinkAsync(AroniaTestHost host, string sha)
    {
        var answer = (await host.Authoring.GetJson($"uploads/{sha}/link")).Expect(HttpStatusCode.OK);
        var expires = RestrictedAssets.ExpiryFor(host.Clock.GetUtcNow());
        Assert.Equal(expires, DateTimeOffset.Parse((string)answer.Json["expiresAt"]!, CultureInfo.InvariantCulture));
        var url = (string)answer.Json["url"]!;
        Assert.StartsWith($"/api/authoring/v1/uploads/{sha}/content?access=", url, StringComparison.Ordinal);
        return url;
    }

    private static async Task<HttpResponseMessage> SendAsync(AroniaTestHost host, HttpMethod method, string url, Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(url, UriKind.RelativeOrAbsolute));
        configure?.Invoke(request);
        return await host.Query.SendAsync(request, Ct);
    }

    [Fact]
    public void A_link_is_bound_to_its_blob_environment_and_expiry()
    {
        var mediaKey = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var key = UploadLinks.DeriveKey(mediaKey, "production");
        var other = UploadLinks.DeriveKey(mediaKey, "staging");
        var now = new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero);
        var expires = RestrictedAssets.ExpiryFor(now);
        var sha = new string('a', 64);
        var value = UploadLinks.Sign(key, sha, expires);

        Assert.True(UploadLinks.Verify(key, sha, value, now));
        Assert.False(UploadLinks.Verify(other, sha, value, now));
        Assert.False(UploadLinks.Verify(key, new string('b', 64), value, now));
        Assert.False(UploadLinks.Verify(key, sha, value, expires));
        Assert.False(UploadLinks.Verify(key, sha, value + "x", now));
        Assert.False(UploadLinks.Verify(key, sha, "", now));
        // A URL that reaches further than the end of the next hour is not this host's rule, even with its own key.
        var stretched = UploadLinks.Sign(key, sha, RestrictedAssets.ExpiryFor(now) + TimeSpan.FromHours(1));
        Assert.False(UploadLinks.Verify(key, sha, stretched, now));
    }

    [Fact]
    public async Task A_link_plays_without_a_token_supports_ranges_and_ignores_transform_parameters()
    {
        await using var host = await StartAsync();
        var bytes = Wav(4000);
        var sha = await UploadAsync(host, bytes, "interview.wav", "audio/wav");
        var url = await LinkAsync(host, sha);

        // No bearer token: the media element's request carries none.
        using (var whole = await SendAsync(host, HttpMethod.Get, url))
        {
            Assert.Equal(HttpStatusCode.OK, whole.StatusCode);
            Assert.Equal(bytes, await whole.Content.ReadAsByteArrayAsync(Ct));
            Assert.Equal("audio/wav", whole.Content.Headers.ContentType!.MediaType);
            Assert.Equal($"\"{sha}\"", whole.Headers.ETag!.ToString());
            Assert.Equal("nosniff", whole.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.StartsWith("sandbox", whole.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
            Assert.Equal("inline", whole.Content.Headers.ContentDisposition!.DispositionType);
            Assert.Equal("same-origin", whole.Headers.GetValues("Cross-Origin-Resource-Policy").Single());
            Assert.True(whole.Headers.CacheControl!.Private);
            Assert.InRange(whole.Headers.CacheControl.MaxAge!.Value, TimeSpan.FromHours(1), TimeSpan.FromHours(2));
            Assert.Contains(whole.Headers.AcceptRanges, r => r.Contains("bytes", StringComparison.Ordinal));
        }

        // First, middle and suffix ranges are 206 with the right bytes and Content-Range.
        foreach (var (range, expected, contentRange) in new (RangeHeaderValue, byte[], string)[]
        {
            (new RangeHeaderValue(0, 99), bytes[..100], $"bytes 0-99/{bytes.Length}"),
            (new RangeHeaderValue(1500, 1699), bytes[1500..1700], $"bytes 1500-1699/{bytes.Length}"),
            (new RangeHeaderValue(null, 100), bytes[^100..], $"bytes {bytes.Length - 100}-{bytes.Length - 1}/{bytes.Length}"),
        })
        {
            using var part = await SendAsync(host, HttpMethod.Get, url, r => r.Headers.Range = range);
            Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
            Assert.Equal(expected, await part.Content.ReadAsByteArrayAsync(Ct));
            Assert.Equal(contentRange, part.Content.Headers.ContentRange!.ToString());
            Assert.Equal("audio/wav", part.Content.Headers.ContentType!.MediaType);
        }

        // A range past the end is 416 with the length.
        using (var unsatisfiable = await SendAsync(host, HttpMethod.Get, url, r => r.Headers.Range = new RangeHeaderValue(bytes.Length, null)))
        {
            Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, unsatisfiable.StatusCode);
            Assert.Equal($"bytes */{bytes.Length}", unsatisfiable.Content.Headers.ContentRange!.ToString());
        }

        // If-Range: a matching ETag gets the range, another gets the whole file.
        using (var sameTag = await SendAsync(host, HttpMethod.Get, url, r =>
        {
            r.Headers.Range = new RangeHeaderValue(0, 9);
            r.Headers.TryAddWithoutValidation("If-Range", $"\"{sha}\"");
        }))
        {
            Assert.Equal(HttpStatusCode.PartialContent, sameTag.StatusCode);
            Assert.Equal(bytes[..10], await sameTag.Content.ReadAsByteArrayAsync(Ct));
        }
        using (var otherTag = await SendAsync(host, HttpMethod.Get, url, r =>
        {
            r.Headers.Range = new RangeHeaderValue(0, 9);
            r.Headers.TryAddWithoutValidation("If-Range", "\""
                + new string('0', 64) + "\"");
        }))
        {
            Assert.Equal(HttpStatusCode.OK, otherTag.StatusCode);
            Assert.Equal(bytes, await otherTag.Content.ReadAsByteArrayAsync(Ct));
        }

        // HEAD answers as the GET would, with no body.
        using (var head = await SendAsync(host, HttpMethod.Head, url))
        {
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            Assert.Equal(bytes.Length, head.Content.Headers.ContentLength);
            Assert.Equal("audio/wav", head.Content.Headers.ContentType!.MediaType);
            Assert.Empty(await head.Content.ReadAsByteArrayAsync(Ct));
        }

        // Transform parameters are not read: the original file comes back whole.
        using (var withTransform = await SendAsync(host, HttpMethod.Get, url + "&w=64&fmt=webp&preset=card&h=10"))
        {
            Assert.Equal(HttpStatusCode.OK, withTransform.StatusCode);
            Assert.Equal(bytes, await withTransform.Content.ReadAsByteArrayAsync(Ct));
            Assert.Equal("audio/wav", withTransform.Content.Headers.ContentType!.MediaType);
        }
    }

    [Fact]
    public async Task A_missing_altered_expired_or_other_blobs_link_is_refused()
    {
        await using var host = await StartAsync();
        var bytes = Wav(2000);
        var sha = await UploadAsync(host, bytes, "interview.wav", "audio/wav");
        var url = await LinkAsync(host, sha);
        var access = url[(url.IndexOf('?', StringComparison.Ordinal) + 1)..];
        var value = access[(UploadLinks.Parameter.Length + 1)..];

        // Missing access.
        using (var none = await SendAsync(host, HttpMethod.Get, $"/api/authoring/v1/uploads/{sha}/content"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, none.StatusCode);
            var problem = JsonNode.Parse(await none.Content.ReadAsStringAsync(Ct))!;
            Assert.Equal("refused", (string?)problem["code"]);
            Assert.Equal("signatureRequired", (string?)problem["reason"]);
        }

        // Altered signature, or expiry pushed further.
        foreach (var altered in new[]
        {
            url[..^1] + (url[^1] == 'A' ? 'B' : 'A'),
            url.Replace(value.Split('~')[0], (long.Parse(value.Split('~')[0], CultureInfo.InvariantCulture) + 3600).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal),
        })
        {
            using var refused = await SendAsync(host, HttpMethod.Get, altered);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            var problem = JsonNode.Parse(await refused.Content.ReadAsStringAsync(Ct))!;
            Assert.Equal("signatureRequired", (string?)problem["reason"]);
        }

        // Another blob's SHA-256 with this link.
        var otherBytes = Wav(2200);
        otherBytes[100] ^= 0xFF;
        var otherSha = await UploadAsync(host, otherBytes, "other.wav", "audio/wav");
        using (var elsewhere = await SendAsync(host, HttpMethod.Get, $"/api/authoring/v1/uploads/{otherSha}/content?{access}"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, elsewhere.StatusCode);
            var problem = JsonNode.Parse(await elsewhere.Content.ReadAsStringAsync(Ct))!;
            Assert.Equal("signatureRequired", (string?)problem["reason"]);
        }

        // Valid a second before its expiry, refused at its expiry.
        var expires = RestrictedAssets.ExpiryFor(host.Clock.GetUtcNow());
        host.Clock.Advance(expires - host.Clock.GetUtcNow() - TimeSpan.FromSeconds(1));
        using (var before = await SendAsync(host, HttpMethod.Get, url))
        {
            Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        }
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        using (var expired = await SendAsync(host, HttpMethod.Get, url))
        {
            Assert.Equal(HttpStatusCode.Forbidden, expired.StatusCode);
            var problem = JsonNode.Parse(await expired.Content.ReadAsStringAsync(Ct))!;
            Assert.Equal("signatureRequired", (string?)problem["reason"]);
        }
    }

    [Fact]
    public async Task An_unpublished_file_plays_and_only_a_caller_with_content_read_gets_a_link()
    {
        await using var host = await StartAsync();
        var sha = await UploadAsync(host, Pdf, "draft.pdf", "application/pdf");
        // An asset entry that is only a draft: the link still serves its file.
        await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "file",
            ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["title"] = "Draft attachment" },
        });

        var url = await LinkAsync(host, sha);
        using (var file = await SendAsync(host, HttpMethod.Get, url))
        {
            Assert.Equal(HttpStatusCode.OK, file.StatusCode);
            Assert.Equal(Pdf, await file.Content.ReadAsByteArrayAsync(Ct));
            Assert.Equal("application/pdf", file.Content.Headers.ContentType!.MediaType);
            Assert.Equal("attachment", file.Content.Headers.ContentDisposition!.DispositionType);
        }

        // No link without content:read (the token has only content:write).
        var writerToken = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["name"] = "Writer",
            ["scopes"] = new JsonArray("content:write"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        using (var writer = host.CreateAuthoringClient(writerToken))
        {
            (await writer.GetJson($"uploads/{sha}/link")).Problem(HttpStatusCode.Forbidden, "refused", "missingScope");
        }

        // Anonymous callers get no link either, and a missing or malformed blob is not found.
        using (var anonymous = host.CreateAuthoringClient(null))
        {
            (await anonymous.GetJson($"uploads/{sha}/link")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "missingToken");
        }
        (await host.Authoring.GetJson($"uploads/{new string('0', 64)}/link")).Problem(HttpStatusCode.NotFound, "not_found", "blob");
        (await host.Authoring.GetJson("uploads/not-a-sha/link")).Problem(HttpStatusCode.NotFound, "not_found", "blob");
    }
}
