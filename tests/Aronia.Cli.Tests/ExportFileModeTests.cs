using System.Net;
using System.Runtime.InteropServices;
using Aronia.Cli.Host;
using Aronia.Cli.Plans;

namespace Aronia.Cli.Tests;

/// <summary>What the CLI saves may be unpublished: on Unix a new file, and the temporary one before it, is for its user only.</summary>
public sealed class ExportFileModeTests : IDisposable
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode Shared = Private | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private readonly string _folder = Directory.CreateTempSubdirectory("aronia-file-mode-").FullName;
    private readonly int _umask;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [DllImport("libc")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int umask(int mask);

    public ExportFileModeTests()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows has no Unix file modes.");
        // The usual umask, 022, which lets everyone read a new file.
        _umask = umask(0x12);
    }

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows())
        {
            _ = umask(_umask);
        }
        Directory.Delete(_folder, recursive: true);
    }

    private static UnixFileMode ModeOf(string path) => OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(path);

    private string Existing()
    {
        var path = Path.Combine(_folder, "existing.txt");
        File.WriteAllText(path, "old");
        Assert.Equal(Shared, ModeOf(path));
        return path;
    }

    [Fact]
    public async Task A_batch_writes_new_files_for_the_user_only_and_keeps_the_mode_of_old_ones()
    {
        var (created, existing) = (Path.Combine(_folder, "new.txt"), Existing());
        using var batch = new FileBatch();
        await batch.WriteTextAsync(created, "new", Ct);
        await batch.WriteTextAsync(existing, "new", Ct);
        Assert.Equal(Private, ModeOf(batch.StagedPath(created)));
        Assert.Equal(Private, ModeOf(batch.StagedPath(existing)));

        batch.Commit(Ct);

        Assert.Equal(Private, ModeOf(created));
        Assert.Equal(Shared, ModeOf(existing));
        Assert.Equal("new", await File.ReadAllTextAsync(existing, Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_saved_file_is_for_the_user_only_unless_it_replaces_one(bool existed)
    {
        var path = existed ? Existing() : Path.Combine(_folder, "saved.txt");
        UnixFileMode? partial = null;
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new Observed(() => partial = ModeOf(Assert.Single(Directory.GetFiles(_folder, "*.part"))))),
        };

        await FileTransfer.SaveAsync(new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = _folder }, new Uri("http://localhost:5999"), response, path, "the file", Ct);

        Assert.Equal(Private, partial);
        Assert.Equal(existed ? Shared : Private, ModeOf(path));
        Assert.Equal("a", await File.ReadAllTextAsync(path, Ct));
        Assert.Empty(Directory.GetFiles(_folder, "*.part"));
    }

    /// <summary>One byte, and a look at the folder before the end.</summary>
    private sealed class Observed(Action atEnd) : MemoryStream([(byte)'a'])
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                atEnd();
            }
            return read;
        }
    }
}
