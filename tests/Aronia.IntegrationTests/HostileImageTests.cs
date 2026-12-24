using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using NetVips;
using Aronia.Media.NetVips;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Hostile files through the whole media path over HTTP (09's upload safety, 10's media, M10-A's image limits): the
/// upload (sniffing, the header checks, location stripping), an image asset made of it and published, the original
/// served, and transforms rendered. Every file is refused with a typed problem or served safely (the stored type,
/// <c>nosniff</c>, <c>Content-Security-Policy: sandbox</c>, active types as attachments, never HTML or script), with no
/// 5xx, every request quick, and libvips' memory high-water mark low.
/// </summary>
public sealed class HostileImageTests : IDisposable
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

    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(10);

    private const long MemoryBudget = 400L * 1024 * 1024;

    private static readonly string[] TypedUploadRefusals = ["badUpload", "imageTooLarge", "uploadTooLarge"];

    /// <summary>8 MB of metadata made to be read over and over behind a real JPEG: each file is one with a location or without, in time that follows its size.</summary>
    [Theory]
    [InlineData("exif", true)]
    [InlineData("exif-gps", true)]
    [InlineData("iptc", false)]
    [InlineData("xmp", false)]
    [InlineData("xmp-open", false)]
    [InlineData("xmp-utf16", false)]
    [InlineData("video", false)]
    [Trait("Timing", "true")]
    public async Task Metadata_that_repeats_itself_is_read_in_time_that_follows_its_size(string kind, bool located)
    {
        // A header whose folder is a long way on, so that every header here shares it.
        static byte[] Exif(uint folder)
        {
            byte[] header = [.. "Exif\0\0II*\0"u8, 0, 0, 0, 0];
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(10), folder);
            return header;
        }
        byte[] unit = kind switch
        {
            "exif" => Exif(60_000),
            "exif-gps" => [.. Exif(8), 1, 0, 0x25, 0x88, 4, 0, 1, 0, 0, 0, 0x60, 0xEA, 0, 0],
            "iptc" => [.. "8BIM\u0004\u0004\0\0\0\u0001\0\0"u8, 0x1C, 2, 5, 0, 0],
            "xmp" => [.. "<exif:GPSLatitude></exif:GPSLatitude>"u8],
            "xmp-open" => [.. "</a:GPSLatitude"u8],
            "xmp-utf16" => Encoding.Unicode.GetBytes("GPSLatitude=''"),
            _ => [0xA9, .. "xyz"u8],
        };
        byte[] Of(int size)
        {
            var bytes = new byte[size];
            Jpeg(32, 32).CopyTo(bytes, 0);
            for (var at = 4096; at + unit.Length <= bytes.Length; at += unit.Length)
            {
                unit.CopyTo(bytes, at);
            }
            return bytes;
        }
        var uploads = new Aronia.Media.BlobUploads(new Aronia.Media.MediaOptions { StagingDirectory = _blobs }, new Aronia.Media.FileSystemBlobStore(_blobs), new NetVipsImageProcessor());
        var watch = Stopwatch.StartNew();
        using var upload = await uploads.StageAsync(new MemoryStream(Of(8 * 1024 * 1024)), "photo.jpg", Ct);
        Assert.True(watch.Elapsed < RequestBudget, $"{kind}: {watch.Elapsed}");
        Assert.Equal(located, upload.LocationStripped);

        // In one piece, the best of a few runs, so a busy machine counts for little: a scan that starts over takes 16 times as long for 4 times the bytes.
        var (small, large) = (Of(1024 * 1024), Of(4 * 1024 * 1024));
        var (quarter, whole) = (double.MaxValue, double.MaxValue);
        for (var i = 0; i < 5; i++)
        {
            quarter = Math.Min(quarter, Took(small));
            whole = Math.Min(whole, Took(large));
        }
        Assert.True(whole / Math.Max(quarter, 5) <= 10, $"{kind}: {quarter} ms, then {whole} ms");

        static double Took(byte[] data)
        {
            var clock = Stopwatch.StartNew();
            Aronia.Media.LocationMetadata.IsIn(data);
            return clock.Elapsed.TotalMilliseconds;
        }

        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();
        Assert.Throws<OperationCanceledException>(() => Aronia.Media.LocationMetadata.IsInFile(upload.Path, stopped.Token));
    }

    /// <summary>An image of <paramref name="count"/> parts more than it needs (a WebP: a quarter of that, two for each frame), each as small as the format has them.</summary>
    private static byte[] Parts(string kind, int count)
    {
        static byte[] Repeat(byte[] unit, int count)
        {
            var all = new byte[unit.Length * count];
            for (var at = 0; at < all.Length; at += unit.Length)
            {
                unit.CopyTo(all, at);
            }
            return all;
        }
        switch (kind)
        {
            case "png":
                using (var chunk = new MemoryStream())
                {
                    Chunk(chunk, "abCd", []);
                    var png = Png(8, 8, 8);
                    // Behind the header.
                    return [.. png[..33], .. Repeat(chunk.ToArray(), count), .. png[33..]];
                }
            case "webp":
                var webp = Animation(2, "webp");
                var frame = webp.AsSpan().LastIndexOf("ANMF"u8);
                webp = [.. webp, .. Repeat(webp[frame..], count / 8)];
                BinaryPrimitives.WriteInt32LittleEndian(webp.AsSpan(4), webp.Length - 8);
                return webp;
            case "avif":
                using (var small = (Image.Black(16, 16, bands: 3) + 90).Cast(Enums.BandFormat.Uchar))
                {
                    return [.. small.HeifsaveBuffer(compression: Enums.ForeignHeifCompression.Av1, effort: 0), .. Repeat([0, 0, 0, 8, .. "free"u8], count)];
                }
            default:
                var jpeg = Jpeg(32, 32);
                return [.. jpeg[..2], .. Repeat([0xFF, Convert.ToByte(kind, 16), 0, 2], count), .. jpeg[2..]];
        }
    }

    /// <summary>An image of very many parts is refused before the image library opens it, in time that follows its size; one with as many as a large real one has is taken.</summary>
    [Theory]
    [InlineData("E1", 4_000)]
    [InlineData("E2", 4_000)]
    [InlineData("ED", 4_000)]
    [InlineData("EE", 4_000)]
    [InlineData("png", 90_000)]
    [InlineData("webp", 1_600)]
    [InlineData("avif", 4_000)]
    [Trait("Timing", "true")]
    public async Task An_image_of_very_many_parts_is_refused_unopened(string kind, int taken)
    {
        var uploads = new Aronia.Media.BlobUploads(new Aronia.Media.MediaOptions { StagingDirectory = _blobs }, new Aronia.Media.FileSystemBlobStore(_blobs), new NetVipsImageProcessor());
        using (await uploads.StageAsync(new MemoryStream(Parts(kind, taken)), "photo", Ct))
        {
        }
        var (small, large) = (Parts(kind, 150_000), Parts(kind, 600_000));
        var (quarter, whole) = (double.MaxValue, double.MaxValue);
        for (var i = 0; i < 3; i++)
        {
            quarter = Math.Min(quarter, await Took(small));
            whole = Math.Min(whole, await Took(large));
        }
        Assert.True(whole / Math.Max(quarter, 20) <= 10, $"{kind}: {quarter} ms, then {whole} ms");

        async Task<double> Took(byte[] file)
        {
            var clock = Stopwatch.StartNew();
            var refused = await Assert.ThrowsAsync<Problems.ProblemException>(() => uploads.StageAsync(new MemoryStream(file), "photo", Ct));
            Assert.Contains("is made of more than", refused.Message, StringComparison.Ordinal);
            return clock.Elapsed.TotalMilliseconds;
        }
    }

    [Fact]
    [Trait("Timing", "true")]
    public async Task A_stored_image_of_very_many_parts_or_without_its_file_is_not_rendered()
    {
        await using var host = await StartAsync();
        var upload = (await MediaTests.UploadAsync(host, Jpeg(640, 480), "photo.jpg", "image/jpeg")).Expect(HttpStatusCode.Created);
        var create = await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "image", ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = (string)upload.Json["blob"]!["sha256"]! }, ["alt"] = "Photo" },
        });
        var asset = (string)create.Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{asset}/publish")).Expect(HttpStatusCode.OK);
        // As a file stored before the limit was.
        await File.WriteAllBytesAsync(Assert.Single(Directory.GetFiles(_blobs, "*", SearchOption.AllDirectories)), Parts("E2", 800_000), Ct);
        var watch = Stopwatch.StartNew();
        using var response = await host.Query.GetAsync($"assets/{asset}/photo.jpg?w=64&fmt=webp", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("badTransform", (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!["reason"]);
        Assert.True(watch.Elapsed < RequestBudget, $"{watch.Elapsed}");
        // And one whose file is gone is missing, as it is in every store.
        File.Delete(Assert.Single(Directory.GetFiles(_blobs, "*", SearchOption.AllDirectories)));
        (await host.Query.GetJson($"/api/query/v1/assets/{asset}/photo.jpg?w=64&fmt=webp")).Problem(HttpStatusCode.NotFound, "not_found", "asset");
    }

    // -----------------------------------------------------------------------------------------------------------------
    // The files
    // -----------------------------------------------------------------------------------------------------------------

    private static byte[] Jpeg(int width, int height) => MediaTests.Jpeg(width, height);

    /// <summary>A small JPEG whose frame header claims another size (a decompression bomb's header on a tiny file).</summary>
    private static byte[] JpegClaiming(int width, int height)
    {
        var bytes = Jpeg(16, 16);
        for (var i = 2; i < bytes.Length - 9; i++)
        {
            if (bytes[i] == 0xFF && bytes[i + 1] is 0xC0 or 0xC2)
            {
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i + 5), (ushort)height);
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i + 7), (ushort)width);
                return bytes;
            }
        }
        throw new InvalidOperationException("No SOF marker.");
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }
        }
        return ~crc;
    }

    internal static void Chunk(Stream output, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        output.Write(length);
        var typed = new byte[4 + data.Length];
        Encoding.ASCII.GetBytes(type).CopyTo(typed, 0);
        data.CopyTo(typed.AsSpan(4));
        output.Write(typed);
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(typed));
        output.Write(crc);
    }

    /// <summary>
    /// A grey PNG of <paramref name="width"/>×<paramref name="height"/> (8-bit, or 16-bit RGBA): with <paramref name="rows"/>
    /// rows of zeros compressed (all of them is a zlib bomb: megabytes of pixels in kilobytes; fewer is a truncated image).
    /// </summary>
    private static byte[] Png(int width, int height, int rows, bool rgba16 = false)
    {
        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)height);
        header[8] = (byte)(rgba16 ? 16 : 8);
        header[9] = (byte)(rgba16 ? 6 : 0);
        Chunk(output, "IHDR", header);
        using (var compressed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                var row = new byte[1 + ((long)width * (rgba16 ? 8 : 1))];
                for (var y = 0; y < rows; y++)
                {
                    zlib.Write(row);
                }
            }
            Chunk(output, "IDAT", compressed.ToArray());
        }
        Chunk(output, "IEND", []);
        return output.ToArray();
    }

    /// <summary>An animation of <paramref name="frames"/> frames of 8×8, as GIF or WebP.</summary>
    private static byte[] Animation(int frames, string format)
    {
        // Every frame different (the y coordinate), so no encoder folds them into one.
        using var xyz = Image.Xyz(8, 8 * frames);
        using var strip = (xyz[1] % 251).Cast(Enums.BandFormat.Uchar);
        using var paged = strip.Mutate(m => m.Set(GValue.GIntType, "page-height", 8));
        return format == "gif" ? paged.GifsaveBuffer() : paged.WebpsaveBuffer();
    }

    /// <summary>A 1×1 GIF whose logical screen claims 65535×65535 (the canvas a decoder may allocate).</summary>
    private static byte[] GifWithHugeScreen()
    {
        using var dot = Image.Black(1, 1).Cast(Enums.BandFormat.Uchar);
        var bytes = dot.GifsaveBuffer();
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6), 65535);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), 65535);
        return bytes;
    }

    /// <summary>A small AVIF whose image spatial extents (every ispe box: a grid's and its tiles') claim a huge image.</summary>
    private static byte[] AvifClaiming(uint width, uint height)
    {
        using var small = (Image.Black(16, 16, bands: 3) + 90).Cast(Enums.BandFormat.Uchar);
        var bytes = small.HeifsaveBuffer(compression: Enums.ForeignHeifCompression.Av1, effort: 0);
        var patched = 0;
        for (var i = 0; i < bytes.Length - 16; i++)
        {
            if (bytes.AsSpan(i, 4).SequenceEqual("ispe"u8))
            {
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i + 8), width);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i + 12), height);
                patched++;
            }
        }
        Assert.True(patched > 0, "The AVIF has no ispe box.");
        return bytes;
    }

    private static IEnumerable<(string Name, string FileName, byte[] Bytes, string ContentType)> Files()
    {
        var jpeg = Jpeg(640, 480);
        yield return ("a valid JPEG (control)", "control.jpg", jpeg, "image/jpeg");
        yield return ("a truncated JPEG", "truncated.jpg", jpeg[..(jpeg.Length / 3)], "image/jpeg");
        yield return ("JPEG magic and junk", "junk.jpg", [0xFF, 0xD8, 0xFF, 0xE0, .. Enumerable.Range(0, 4000).Select(i => (byte)(i * 31))], "image/jpeg");
        yield return ("a PNG named and sent as a JPEG", "really-png.jpg", Png(32, 32, 32), "image/jpeg");
        yield return ("a JPEG with HTML after its end", "polyglot.jpg", [.. jpeg, .. "<html><script>alert(document.domain)</script></html>"u8.ToArray()], "image/jpeg");
        yield return ("GIF magic then HTML", "polyglot.gif", [.. "GIF89a"u8.ToArray(), .. "/*<html><script>alert(1)</script>*/"u8.ToArray(), .. new byte[64]], "image/gif");
        yield return ("HTML named as an image", "photo.jpg", "<!doctype html><html><body><script>alert(document.cookie)</script></body></html>"u8.ToArray(), "image/jpeg");
        yield return ("script without a doctype named as an image", "photo2.png", "<script>alert(1)</script><img src=x onerror=alert(2)>"u8.ToArray(), "image/png");
        yield return ("an SVG with script", "logo.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" onload=\"alert(1)\"><script>alert(2)</script></svg>"u8.ToArray(), "image/svg+xml");
        yield return ("an SVG behind an XML declaration and a comment", "logo2.svg", "<?xml version=\"1.0\"?><!-- x --><svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(3)</script></svg>"u8.ToArray(), "image/svg+xml");
        yield return ("an XHTML page", "page.xhtml", "<?xml version=\"1.0\"?><html xmlns=\"http://www.w3.org/1999/xhtml\"><script>alert(4)</script></html>"u8.ToArray(), "application/xhtml+xml");
        yield return ("text named as an image", "notes.jpg", "Just some notes."u8.ToArray(), "image/jpeg");
        yield return ("a JPEG claiming 60000×60000", "bomb.jpg", JpegClaiming(60000, 60000), "image/jpeg");
        yield return ("a PNG claiming 100000×100000", "bomb.png", Png(100_000, 100_000, 0), "image/png");
        yield return ("a 64 MP PNG zlib bomb (allowed)", "zbomb.png", Png(8000, 8000, 8000), "image/png");
        yield return ("a 64 MP PNG with one row of data", "short.png", Png(8000, 8000, 1), "image/png");
        yield return ("a 49 MP 16-bit RGBA PNG, 392 MB decoded (allowed)", "deep.png", Png(7000, 7000, 7000, rgba16: true), "image/png");
        yield return ("a GIF of 300 frames", "frames.gif", Animation(300, "gif"), "image/gif");
        yield return ("a WebP of 300 frames", "frames.webp", Animation(300, "webp"), "image/webp");
        yield return ("a GIF of 256 frames (allowed)", "frames256.gif", Animation(256, "gif"), "image/gif");
        yield return ("a 1×1 GIF on a 65535×65535 screen", "screen.gif", GifWithHugeScreen(), "image/gif");
        yield return ("an AVIF claiming 100000×100000", "grid.avif", AvifClaiming(100_000, 100_000), "image/avif");
        yield return ("an AVIF claiming 8000×8000 (under the limits)", "grid2.avif", AvifClaiming(8000, 8000), "image/avif");
    }

    // -----------------------------------------------------------------------------------------------------------------

    private Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_blobs).UseNetVips());

    [Fact]
    [Trait("Timing", "true")]
    public async Task Hostile_files_are_refused_with_a_typed_problem_or_served_safely_quickly_and_in_little_memory()
    {
        await using var host = await StartAsync();
        var failures = new List<string>();
        var report = new List<string>();
        var startMem = Stats.MemHighwater;

        async Task<T> Timed<T>(string what, Func<Task<T>> call)
        {
            var watch = Stopwatch.StartNew();
            var result = await call();
            if (watch.Elapsed > RequestBudget)
            {
                failures.Add($"{what} took {watch.Elapsed.TotalSeconds:0.0} s");
            }
            return result;
        }

        foreach (var (name, fileName, bytes, contentType) in Files())
        {
            var upload = await Timed($"{name}: upload", () => MediaTests.UploadAsync(host, bytes, fileName, contentType));
            var line = $"{name} ({bytes.Length} bytes): upload {(int)upload.Status}";
            if (CheckProblem(upload, $"{name}: upload", failures) is { } refused)
            {
                if (!TypedUploadRefusals.Contains(refused))
                {
                    failures.Add($"{name}: upload refused with {refused}");
                }
                report.Add($"{line} {refused}");
                continue;
            }
            var blob = upload.Json["blob"]!;
            var sha = (string)blob["sha256"]!;
            var mediaType = (string)blob["mediaType"]!;
            line += $" as {mediaType}";
            if (mediaType is "text/html" or "application/xhtml+xml" || mediaType.Contains("javascript", StringComparison.Ordinal))
            {
                // A blob may hold anything; what matters is how it would be served, which an image asset decides below.
                line += " (active)";
            }

            var create = await host.Authoring.PostJson("entries", new JsonObject
            {
                ["type"] = "image", ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["alt"] = name },
            });
            if (CheckProblem(create, $"{name}: image asset", failures) is { } notAnImage)
            {
                report.Add($"{line}; image asset {(int)create.Status} {notAnImage}");
                continue;
            }
            var asset = (string)create.Json["entry"]!["id"]!;
            (await host.Authoring.PostJson($"entries/{asset}/publish")).Expect(HttpStatusCode.OK);
            line += "; published";

            foreach (var url in new[]
            {
                $"assets/{asset}/{fileName}", $"assets/{asset}/x.html", $"assets/{asset}/{fileName}?w=640&fmt=webp",
                $"assets/{asset}/{fileName}?w=64&fmt=jpeg", $"assets/{asset}/{fileName}?w=1080&fmt=avif",
            })
            {
                using var response = await Timed($"{name}: GET {url}", () => host.Query.GetAsync(url, Ct));
                var body = await response.Content.ReadAsByteArrayAsync(Ct);
                line += $"; {url[(url.LastIndexOf('/') + 1)..]} {(int)response.StatusCode}";
                if ((int)response.StatusCode >= 500)
                {
                    failures.Add($"{name}: GET {url} answered {(int)response.StatusCode}: {Encoding.UTF8.GetString(body)}");
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    var problem = response.Content.Headers.ContentType?.MediaType == "application/problem+json" ? JsonNode.Parse(body) : null;
                    if (problem is null || Problems.ReasonCatalog.Find((string?)problem["code"] ?? "", (string?)problem["reason"] ?? "") is null)
                    {
                        failures.Add($"{name}: GET {url} answered {(int)response.StatusCode} without a typed problem");
                    }
                    line += $" {(string?)problem?["reason"]}";
                    continue;
                }
                var served = response.Content.Headers.ContentType?.MediaType ?? "";
                line += $" {served}";
                if (!response.Headers.TryGetValues("X-Content-Type-Options", out var nosniff) || !nosniff.Contains("nosniff"))
                {
                    failures.Add($"{name}: GET {url} has no nosniff");
                }
                if (!response.Headers.TryGetValues("Content-Security-Policy", out var csp) || !csp.Any(v => v.Contains("sandbox", StringComparison.Ordinal)))
                {
                    failures.Add($"{name}: GET {url} has no CSP sandbox");
                }
                if (served is "text/html" or "application/xhtml+xml" or "text/javascript" or "application/javascript" or "")
                {
                    failures.Add($"{name}: GET {url} serves {served}");
                }
                if (Aronia.Media.MediaTypes.IsActive(served) && response.Content.Headers.ContentDisposition?.DispositionType != "attachment")
                {
                    failures.Add($"{name}: GET {url} serves the active type {served} inline");
                }
                if (!url.Contains('?', StringComparison.Ordinal) && served != mediaType)
                {
                    failures.Add($"{name}: GET {url} serves {served}, not the sniffed {mediaType}");
                }
            }
            report.Add(line);
        }

        var used = Stats.MemHighwater - startMem;
        report.Add($"libvips memory high-water mark: {Stats.MemHighwater / (1024 * 1024)} MB (from {startMem / (1024 * 1024)} MB)");
        TestContext.Current.SendDiagnosticMessage(string.Join("\n", report));
        if (Environment.GetEnvironmentVariable("ARONIA_SECURITY_REPORT") is { Length: > 0 } reportFile)
        {
            await File.AppendAllTextAsync(reportFile, string.Join("\n", report) + "\n", Ct);
        }
        if (Stats.MemHighwater > MemoryBudget)
        {
            failures.Add($"libvips' memory high-water mark is {Stats.MemHighwater / (1024 * 1024)} MB");
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures) + "\n\n" + string.Join("\n", report));
        Assert.True(used >= 0);
    }

    /// <summary>Null for a success; else the problem's reason, after checking it is a typed problem and not a 5xx.</summary>
    private static string? CheckProblem(Reply reply, string what, List<string> failures)
    {
        var status = (int)reply.Status;
        if (status < 400)
        {
            return null;
        }
        if (status >= 500)
        {
            failures.Add($"{what}: answered {status}: {reply.Body?.ToJsonString()}");
            return "internal";
        }
        if (reply.Response.Content.Headers.ContentType?.MediaType != "application/problem+json" || reply.Body is not JsonObject json
            || Problems.ReasonCatalog.Find((string?)json["code"] ?? "", (string?)json["reason"] ?? "") is null)
        {
            failures.Add($"{what}: answered {status} without a typed problem: {reply.Body?.ToJsonString()}");
            return "untyped";
        }
        return (string?)json["reason"];
    }
}
