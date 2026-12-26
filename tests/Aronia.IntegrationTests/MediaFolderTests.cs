using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Aronia.AspNetCore;
using Aronia.Media;
using Aronia.Problems;

#pragma warning disable CA1416 // The tests that ask for a Unix file mode are skipped on Windows.

namespace Aronia.IntegrationTests;

/// <summary>Who may read what the host keeps on disk, and what it takes as a signing key, a focal point and an upload's size.</summary>
public sealed class MediaFolderTests : IDisposable
{
    private const UnixFileMode Folder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private readonly string _folder = Directory.CreateTempSubdirectory("aronia-folders-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Folders_the_host_makes_are_its_users_alone_and_one_that_is_there_keeps_its_access()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Files take their folder's rights there.");
        var root = Path.Combine(_folder, "data", "blobs");
        var store = new FileSystemBlobStore(root);
        var key = BlobKeys.NewBlob(new string('a', 64));
        Assert.True(Directory.Exists(root));
        Assert.Equal(Folder, File.GetUnixFileMode(root));
        Assert.Null(await store.OpenReadAsync(key, Ct));
        Assert.False(await store.ExistsAsync(key, Ct));
        await store.DeleteAsync(key, Ct);
        await store.PutAsync(key, new MemoryStream("notes"u8.ToArray()), Ct);
        Assert.Equal(Folder, File.GetUnixFileMode(root));

        var shared = Path.Combine(_folder, "shared");
        Directory.CreateDirectory(shared, Folder | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        var access = File.GetUnixFileMode(shared);
        _ = new FileSystemBlobStore(shared);
        Assert.Equal(access, new MediaOptions { StagingDirectory = shared } is var options && options.ReadyStaging() == shared ? File.GetUnixFileMode(shared) : default);

        // Whatever the folder allows, a staged file is private.
        using var upload = await new BlobUploads(options, store).StageAsync(new MemoryStream("notes"u8.ToArray()), "notes.txt", Ct);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(upload.Path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("site")]
    public void An_ordinary_host_refuses_a_blob_folder_it_cannot_make(string? role)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Uses a path on /proc.");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        if (role is not null)
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Aronia:Roles"] = role });
        }
        var refused = Assert.ThrowsAny<Exception>(() => builder.AddAronia(cms => cms.UseFileSystemBlobs("/proc/nope/blobs")));
        Assert.Contains("/proc/nope", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_staging_folder_in_a_shared_place_is_taken_only_when_it_is_a_real_folder_of_this_users()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The temp folder is the user's own there.");
        var open = Path.Combine(_folder, "open");
        Directory.CreateDirectory(open, Folder | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        Assert.True(PrivateFiles.Claim(open));
        Assert.Equal(Folder, File.GetUnixFileMode(open));

        var elsewhere = Path.Combine(_folder, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        var access = File.GetUnixFileMode(elsewhere);
        var link = Path.Combine(_folder, "link");
        Directory.CreateSymbolicLink(link, elsewhere);
        Assert.False(PrivateFiles.Claim(link));
        Assert.Equal(access, File.GetUnixFileMode(elsewhere));
        if (Environment.UserName != "root")
        {
            Assert.False(PrivateFiles.Claim("/usr"));
        }
    }

    [Theory]
    [InlineData("file")]
    [InlineData("link")]
    [InlineData("folder")]
    public void The_default_staging_folder_gives_way_to_what_has_its_name(string there)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The temp folder is the user's own there.");
        var named = Path.Combine(_folder, "aronia-uploads");
        switch (there)
        {
            case "file":
                File.WriteAllText(named, "");
                break;
            case "link":
                Directory.CreateSymbolicLink(named, Path.Combine(_folder, "nowhere"));
                break;
            default:
                Directory.CreateDirectory(named);
                break;
        }
        var options = new MediaOptions { TempDirectory = _folder };
        var staging = options.ReadyStaging();
        Assert.Equal(there == "folder", staging == named);
        Assert.Equal(Folder, File.GetUnixFileMode(staging));
        Assert.Equal(staging, options.ReadyStaging());
        Assert.False(Directory.Exists(Path.Combine(_folder, "nowhere")));
    }

    [Theory]
    [InlineData("heim", "video/mp4", true)]
    [InlineData("hevc", "video/mp4", true)]
    [InlineData("heim", "image/heic", true)]
    [InlineData("isom", "video/mp4", true)]
    [InlineData("isom", "image/heic", false)]
    [InlineData("heim", "image/avif", false)]
    public void A_file_agrees_with_its_row_as_types_are_told_now_or_were_before(string brand, string row, bool agrees) =>
        Assert.Equal(agrees, MediaTypes.Agrees(row, [0, 0, 0, 24, .. "ftyp"u8, .. System.Text.Encoding.ASCII.GetBytes(brand), 0, 0, 0, 0]));

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("not base64!", false)]
    [InlineData("c2hvcnQ=", false)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=", true)]
    public void A_signing_key_is_32_bytes_of_base64_or_none(string? key, bool taken) =>
        Assert.Equal(taken, new MediaOptions { SigningKey = key }.SigningKeyProblem is null);

    [Theory]
    [InlineData("NaN,NaN")]
    [InlineData("0.5,NaN")]
    [InlineData("Infinity,0")]
    public void A_focal_point_is_two_numbers(string point)
    {
        Assert.True(double.TryParse(point.Split(',')[1], CultureInfo.InvariantCulture, out _));
        Assert.Throws<ProblemException>(() => ImageTransform.Parse(new Dictionary<string, string> { ["fp"] = point }));
    }

    [Fact]
    public async Task A_limit_under_the_first_bytes_holds_too()
    {
        var uploads = new BlobUploads(new MediaOptions { StagingDirectory = _folder, MaxFileBytes = 100 }, new FileSystemBlobStore(Path.Combine(_folder, "blobs")));
        var refused = await Assert.ThrowsAsync<ProblemException>(() => uploads.StageAsync(new MemoryStream(new byte[500]), "big.bin", Ct));
        Assert.Equal("uploadTooLarge", refused.Problem.Reason);
        Assert.Empty(Directory.GetFiles(_folder));
    }
}
