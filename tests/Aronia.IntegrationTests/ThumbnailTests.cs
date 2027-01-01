using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Admin;
using Aronia.Hosting;
using Aronia.Identity;
using Aronia.Media;
using Aronia.Media.NetVips;
using Aronia.Media.Thumbnails;
using Aronia.Testing;
using Aronia.TestModel;
using Microsoft.Extensions.DependencyInjection;
using NetVips;

namespace Aronia.IntegrationTests;

/// <summary>
/// Thumbnails of files that aren't images (docs/spec/10-platform.md#media): uploads.file renders the picture a thumbnailer makes,
/// once, and only there; and Aronia.Media.Thumbnails runs its programs within limits. The tests on the real ffmpeg and pdftoppm
/// are skipped where those aren't installed.
/// </summary>
public sealed class ThumbnailTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("aronia-thumbnails-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A one-page PDF, 200×400 points, its top half red. Without a cross-reference table, which readers rebuild.</summary>
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("""
        %PDF-1.4
        1 0 obj
        << /Type /Catalog /Pages 2 0 R >>
        endobj
        2 0 obj
        << /Type /Pages /Kids [3 0 R] /Count 1 >>
        endobj
        3 0 obj
        << /Type /Page /Parent 2 0 R /MediaBox [0 0 200 400] /Contents 4 0 R /Resources << >> >>
        endobj
        4 0 obj
        << /Length 27 >>
        stream
        1 0 0 rg 0 200 200 200 re f
        endstream
        endobj
        trailer
        << /Root 1 0 R /Size 5 >>
        %%EOF

        """.ReplaceLineEndings("\n"));

    private sealed class FakeThumbnailer(Func<string, Task> make) : IThumbnailer
    {
        public int Runs;

        public IReadOnlyCollection<string> MediaTypes => ["application/pdf"];

        public async Task MakeAsync(string path, string mediaType, string outputPath, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Runs);
            Assert.Equal("application/pdf", mediaType);
            Assert.Equal(Pdf, await File.ReadAllBytesAsync(path, cancellationToken));
            await make(outputPath);
        }
    }

    private Task<AroniaTestHost> StartAsync(IThumbnailer? thumbnailer, IReadOnlyDictionary<string, string?>? configuration = null, bool admin = false) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(Path.Combine(_folder, "blobs")).UseNetVips();
            if (admin)
            {
                cms.AddIdentity().AddAdmin();
            }
            if (thumbnailer is not null)
            {
                cms.Services.AddSingleton(thumbnailer);
            }
        }, configuration: configuration);

    private static async Task<string> UploadPdfAsync(AroniaTestHost host) =>
        (string)(await MediaTests.UploadAsync(host, Pdf, "program.pdf", "application/pdf")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;

    private static async Task<HttpResponseMessage> FileAsync(AroniaTestHost host, string sha, string query = "?w=256") =>
        await host.Authoring.GetAsync(new Uri($"uploads/{sha}/file{query}", UriKind.Relative), Ct);

    private static (int Width, int Height) SizeOf(byte[] bytes)
    {
        using var image = Image.NewFromBuffer(bytes);
        return (image.Width, image.Height);
    }

    [Fact]
    public async Task A_picture_of_a_file_is_rendered_like_an_image_and_kept()
    {
        var thumbnailer = new FakeThumbnailer(output => File.WriteAllBytesAsync(output, MediaTests.Jpeg(800, 1200), Ct));
        await using var host = await StartAsync(thumbnailer);
        var sha = await UploadPdfAsync(host);

        for (var i = 0; i < 2; i++)
        {
            using var answer = await FileAsync(host, sha);
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            Assert.Equal("image/webp", answer.Content.Headers.ContentType!.MediaType);
            Assert.Equal((256, 384), SizeOf(await answer.Content.ReadAsByteArrayAsync(Ct)));
        }
        Assert.Equal(1, thumbnailer.Runs);

        // The file itself is as it was.
        using var file = await FileAsync(host, sha, "");
        Assert.Equal("application/pdf", file.Content.Headers.ContentType!.MediaType);
        Assert.Equal(Pdf, await file.Content.ReadAsByteArrayAsync(Ct));
    }

    [Fact]
    public async Task A_public_request_makes_no_thumbnail()
    {
        var thumbnailer = new FakeThumbnailer(output => File.WriteAllBytesAsync(output, MediaTests.Jpeg(), Ct));
        await using var host = await StartAsync(thumbnailer);
        var sha = await UploadPdfAsync(host);
        var server = host.Services.GetRequiredService<AssetServer>();
        var link = (string)(await host.Authoring.GetJson($"uploads/{sha}/link")).Expect(HttpStatusCode.OK).Json["url"]!;
        using var linked = await host.Query.GetAsync(new Uri(link + "&w=256", UriKind.Relative), Ct);
        Assert.Equal("application/pdf", linked.Content.Headers.ContentType!.MediaType);

        var grant = new PreviewAssetGrant(Guid.NewGuid(), host.Clock.GetUtcNow().AddHours(1), sha, null);
        var refused = await Assert.ThrowsAsync<Aronia.Problems.ProblemException>(() =>
            server.ServePreviewAsync(Guid.NewGuid(), grant, new Dictionary<string, string> { ["w"] = "256" }, Ct));
        Assert.Contains("has no transforms", refused.Message, StringComparison.Ordinal);

        var asset = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "file",
            ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["title"] = "Program" },
        });
        using var published = await host.Query.GetAsync(new Uri($"/api/query/v1/assets/{asset}/program.pdf?w=256", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, published.StatusCode);
        Assert.Equal(0, thumbnailer.Runs);
    }

    [Fact]
    public async Task A_file_with_no_picture_is_refused_and_tried_again_an_hour_later()
    {
        var thumbnailer = new FakeThumbnailer(_ => throw new InvalidImageException("the document is encrypted"));
        await using var host = await StartAsync(thumbnailer);
        var sha = await UploadPdfAsync(host);
        for (var i = 0; i < 2; i++)
        {
            using var answer = await FileAsync(host, sha);
            Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
            Assert.Contains("the document is encrypted", await answer.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }
        Assert.Equal(1, thumbnailer.Runs);
        host.Clock.Advance(TimeSpan.FromMinutes(61));
        using var later = await FileAsync(host, sha);
        Assert.Equal(HttpStatusCode.BadRequest, later.StatusCode);
        Assert.Equal(2, thumbnailer.Runs);
    }

    [Fact]
    public async Task A_staging_folder_that_fails_keeps_no_slot()
    {
        var thumbnailer = new FakeThumbnailer(output => File.WriteAllBytesAsync(output, MediaTests.Jpeg(), Ct));
        await using var host = await StartAsync(thumbnailer, new Dictionary<string, string?> { ["Aronia:Media:MaxConcurrentThumbnails"] = "1" });
        var sha = await UploadPdfAsync(host);
        var options = host.Services.GetRequiredService<MediaOptions>();
        var staging = options.StagingDirectory;
        var file = Path.Combine(_folder, "not-a-folder");
        await File.WriteAllTextAsync(file, "", Ct);
        options.StagingDirectory = file;
        using (var failed = await FileAsync(host, sha))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        }
        options.StagingDirectory = staging;
        using var answer = await FileAsync(host, sha).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
    }

    [Fact]
    public async Task What_a_thumbnailer_writes_is_checked_like_an_upload()
    {
        var thumbnailer = new FakeThumbnailer(output => File.WriteAllTextAsync(output, "<svg xmlns='http://www.w3.org/2000/svg'/>", Ct));
        await using var host = await StartAsync(thumbnailer);
        using var answer = await FileAsync(host, await UploadPdfAsync(host));
        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
    }

    [Theory]
    [InlineData(true, "\"thumbnails\":[\"application/pdf\"]")]
    [InlineData(false, "\"thumbnails\":[]")]
    public async Task The_admins_page_says_what_has_thumbnails(bool installed, string expected)
    {
        await using var host = await StartAsync(installed ? new FakeThumbnailer(_ => Task.CompletedTask) : null, admin: true);
        var page = WebUtility.HtmlDecode(await host.Query.GetStringAsync(new Uri("/admin/", UriKind.Relative), Ct));
        Assert.Contains(expected, page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_thumbnailer_a_pdf_has_no_transforms()
    {
        await using var host = await StartAsync(null);
        using var answer = await FileAsync(host, await UploadPdfAsync(host));
        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
    }

    /// <summary>A shell script that stands in for pdftoppm.</summary>
    private ProgramThumbnailer Script(string body, TimeSpan? timeout = null)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The stand-in program is a shell script.");
        var script = Path.Combine(_folder, "pdftoppm-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(script, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return new ProgramThumbnailer(new ThumbnailOptions { Pdftoppm = script, Ffmpeg = "", Timeout = timeout ?? TimeSpan.FromSeconds(30) });
    }

    private async Task<string> MakeAsync(ProgramThumbnailer thumbnailer, string input, string mediaType = "application/pdf")
    {
        var output = Path.Combine(_folder, Guid.NewGuid().ToString("N"));
        await thumbnailer.MakeAsync(input, mediaType, output, Ct);
        return output;
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:01")]
    [InlineData("00:10:01")]
    public async Task A_time_limit_that_cannot_work_stops_the_host_from_starting(string timeout)
    {
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(Path.Combine(_folder, "blobs")).UseNetVips().UseThumbnails(),
            configuration: new Dictionary<string, string?> { ["Aronia:Media:Thumbnails:Timeout"] = timeout }));
        Assert.Contains($"Aronia:Media:Thumbnails:Timeout ({timeout}) must be positive and at most 00:10:00.", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_program_that_stalls_is_stopped()
    {
        var started = Stopwatch.GetTimestamp();
        var failure = await Assert.ThrowsAsync<InvalidImageException>(() => MakeAsync(Script("sleep 60", TimeSpan.FromMilliseconds(300)), "/tmp/a.pdf"));
        Assert.Contains("took longer than 0.3 seconds", failure.Message, StringComparison.Ordinal);
        Assert.InRange(Stopwatch.GetElapsedTime(started), TimeSpan.Zero, TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_program_that_writes_without_end_is_stopped()
    {
        var failure = await Assert.ThrowsAsync<InvalidImageException>(() => MakeAsync(Script("exec cat /dev/zero"), "/tmp/a.pdf"));
        Assert.Contains("wrote more than 16 MB", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_program_that_fails_says_why_without_the_files_path()
    {
        var failure = await Assert.ThrowsAsync<InvalidImageException>(() => MakeAsync(Script("echo \"Can't open /tmp/secret/a.pdf\" >&2; exit 3"), "/tmp/secret/a.pdf"));
        Assert.Contains("exit code 3", failure.Message, StringComparison.Ordinal);
        Assert.Contains("Can't open the file", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_program_sees_none_of_the_hosts_settings()
    {
        Environment.SetEnvironmentVariable("ARONIA_THUMBNAIL_TEST_SECRET", "hunter2");
        try
        {
            var seen = await File.ReadAllTextAsync(await MakeAsync(Script("env"), "/tmp/a.pdf"), Ct);
            Assert.Contains("PATH=", seen, StringComparison.Ordinal);
            Assert.DoesNotContain("hunter2", seen, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ARONIA_THUMBNAIL_TEST_SECRET", null);
        }
    }

    [Fact]
    public void A_missing_program_leaves_its_files_without_thumbnails()
    {
        var thumbnailer = new ProgramThumbnailer(new ThumbnailOptions { Ffmpeg = "no-such-ffmpeg", Pdftoppm = "" });
        Assert.Empty(thumbnailer.MediaTypes);
        Assert.Equal(["no-such-ffmpeg"], thumbnailer.Missing);
    }

    [Fact]
    public async Task Pdftoppm_draws_the_first_page()
    {
        var thumbnailer = new ProgramThumbnailer(new ThumbnailOptions { Ffmpeg = "" });
        Assert.SkipWhen(thumbnailer.MediaTypes.Count == 0, "pdftoppm isn't installed.");
        var input = Path.Combine(_folder, "program.pdf");
        await File.WriteAllBytesAsync(input, Pdf, Ct);
        using var image = Image.NewFromFile(await MakeAsync(thumbnailer, input));
        Assert.Equal((800, 1600), (image.Width, image.Height));
        Assert.Equal([255, 0, 0], image.Getpoint(400, 100)[..3]);
        Assert.Equal([255, 255, 255], image.Getpoint(400, 1500)[..3]);
    }

    [Theory]
    [InlineData("mp4", "video/mp4", "mpeg4")]
    [InlineData("avi", "video/x-msvideo", "mpeg4")]
    [InlineData("webm", "video/webm", "libvpx")]
    public async Task Ffmpeg_takes_a_frame_of_a_video(string extension, string mediaType, string codec)
    {
        var thumbnailer = new ProgramThumbnailer(new ThumbnailOptions { Pdftoppm = "" });
        Assert.SkipWhen(thumbnailer.MediaTypes.Count == 0, "ffmpeg isn't installed.");
        var input = Path.Combine(_folder, "tour." + extension);
        using (var ffmpeg = Process.Start("ffmpeg", ["-nostdin", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=blue:size=320x180:rate=10:duration=1", "-c:v", codec, input]))
        {
            await ffmpeg.WaitForExitAsync(Ct);
            Assert.SkipWhen(ffmpeg.ExitCode != 0, $"This ffmpeg has no {codec} encoder.");
        }
        var bytes = await File.ReadAllBytesAsync(input, Ct);
        Assert.Equal(mediaType, MediaTypes.Sniff(bytes.AsSpan(0, Math.Min(bytes.Length, MediaTypes.SniffLength))));
        using var image = Image.NewFromFile(await MakeAsync(thumbnailer, input, mediaType));
        Assert.Equal((320, 180), (image.Width, image.Height));
        var color = image.Getpoint(160, 90);
        Assert.True(color[2] > 200 && color[0] < 40, string.Join(',', color));
    }

    [Fact]
    public async Task A_video_that_fades_in_has_no_black_thumbnail()
    {
        var thumbnailer = new ProgramThumbnailer(new ThumbnailOptions { Pdftoppm = "" });
        Assert.SkipWhen(thumbnailer.MediaTypes.Count == 0, "ffmpeg isn't installed.");
        var input = Path.Combine(_folder, "fade.mp4");
        // One key frame, the black one it starts with.
        using (var ffmpeg = Process.Start("ffmpeg", ["-nostdin", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=white:size=320x180:rate=25:duration=4", "-vf", "fade=in:0:20", "-c:v", "mpeg4", "-g", "300", input]))
        {
            await ffmpeg.WaitForExitAsync(Ct);
            Assert.Equal(0, ffmpeg.ExitCode);
        }
        using var image = Image.NewFromFile(await MakeAsync(thumbnailer, input, "video/mp4"));
        Assert.True(image.Getpoint(160, 90)[0] > 200);
    }

    [Fact]
    public async Task Ffmpeg_doesnt_follow_a_playlist_that_calls_itself_a_video()
    {
        var thumbnailer = new ProgramThumbnailer(new ThumbnailOptions { Pdftoppm = "" });
        Assert.SkipWhen(thumbnailer.MediaTypes.Count == 0, "ffmpeg isn't installed.");
        var input = Path.Combine(_folder, "tour.mp4");
        await File.WriteAllTextAsync(input, "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXTINF:1,\nhttp://127.0.0.1:9/a.ts\n#EXT-X-ENDLIST\n", Ct);
        await Assert.ThrowsAsync<InvalidImageException>(() => MakeAsync(thumbnailer, input, "video/mp4"));
    }
}
