using System.Text;
using Aronia.Cli.Plans;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// The files an export writes are staged and moved into place together; a failed move puts every file back and leaves no
/// staged or backup file behind. Undo deletes only targets this run put there.
/// </summary>
public sealed class FileBatchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string TempDirectory() => Directory.CreateTempSubdirectory("aronia-file-batch-").FullName;

    private static void SetMode(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, mode);
        }
    }

    private static List<string> Leftovers(string folder) =>
        [.. Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Where(f => f.Contains(".partial", StringComparison.Ordinal) || f.Contains(".backup", StringComparison.Ordinal))];

    private static async Task<(string Folder, (string Final, string Old)[] Files)> StageAsync(int count)
    {
        var folder = TempDirectory();
        var files = new (string Final, string Old)[count];
        for (var i = 0; i < count; i++)
        {
            var path = Path.Combine(folder, $"file-{i}.txt");
            var old = $"old-{i}";
            await File.WriteAllTextAsync(path, old, Ct);
            files[i] = (path, old);
        }
        return (folder, files);
    }

    private static async Task<FileBatch> BatchAsync((string Final, string Old)[] files, string content)
    {
        var batch = new FileBatch();
        foreach (var (final, _) in files)
        {
            await batch.WriteTextAsync(final, content, Ct);
        }
        return batch;
    }


    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Cancelling_a_commit_rolls_back_the_moves_that_were_made(int cancelAfter)
    {
        var (folder, files) = await StageAsync(3);
        using var batch = await BatchAsync(files, "new");
        using var cts = new CancellationTokenSource();
        if (cancelAfter < 0)
        {
            cts.Cancel();
        }

        Assert.ThrowsAny<OperationCanceledException>(() => batch.Commit(cts.Token, index =>
        {
            if (index == cancelAfter)
            {
                cts.Cancel();
            }
        }));
        batch.Dispose();

        foreach (var (path, old) in files)
        {
            Assert.Equal(old, await File.ReadAllTextAsync(path, Ct));
        }
        Assert.Equal([], Leftovers(folder));
    }

    [Fact]
    public async Task A_backup_that_cannot_be_deleted_does_not_roll_back_a_succeeded_commit()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var (folder, files) = await StageAsync(2);
        using var batch = await BatchAsync(files, "new");
        try
        {
            batch.Commit(Ct, index =>
            {
                if (index == files.Length - 1)
                {
                    SetMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                }
            });
            foreach (var (path, _) in files)
            {
                Assert.Equal("new", await File.ReadAllTextAsync(path, Ct));
            }
        }
        finally
        {
            SetMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task A_failed_rollback_does_not_stop_the_others_and_reports_the_first_error()
    {
        var (folder, files) = await StageAsync(4);
        using var batch = await BatchAsync(files, "new");
        var blocked = files[3].Final;
        File.Delete(blocked);
        Directory.CreateDirectory(blocked);
        var keep = Path.Combine(blocked, "keep.txt");
        await File.WriteAllTextAsync(keep, "keep", Ct);

        var error = Assert.Throws<InvalidOperationException>(() => batch.Commit(Ct, index =>
        {
            if (index == 1)
            {
                File.Delete(files[1].Final);
                Directory.CreateDirectory(files[1].Final);
                File.WriteAllText(Path.Combine(files[1].Final, "stays.txt"), "stays");
            }
            if (index == 2)
            {
                throw new InvalidOperationException("first");
            }
        }));

        Assert.Equal("first", error.Message);
        Assert.Equal(files[0].Old, await File.ReadAllTextAsync(files[0].Final, Ct));
        Assert.Equal(files[2].Old, await File.ReadAllTextAsync(files[2].Final, Ct));
        Assert.True(Directory.Exists(files[1].Final));
        Assert.Equal("stays", await File.ReadAllTextAsync(Path.Combine(files[1].Final, "stays.txt"), Ct));
        Assert.Equal("keep", await File.ReadAllTextAsync(keep, Ct));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_failure_at_a_move_restores_the_other_files_and_leaves_no_leftovers(int failing)
    {
        var (folder, files) = await StageAsync(3);
        using var batch = await BatchAsync(files, "new");
        var blocked = files[failing].Final;
        File.Delete(blocked);
        Directory.CreateDirectory(blocked);
        var marker = Path.Combine(blocked, "keep.txt");
        await File.WriteAllTextAsync(marker, "keep", Ct);

        var error = Assert.ThrowsAny<IOException>(() => batch.Commit(Ct));
        batch.Dispose();

        Assert.DoesNotContain("old", error.Message, StringComparison.OrdinalIgnoreCase);
        for (var i = 0; i < files.Length; i++)
        {
            var path = files[i].Final;
            if (i == failing)
            {
                Assert.True(Directory.Exists(path));
                Assert.Equal("keep", await File.ReadAllTextAsync(marker, Ct));
            }
            else
            {
                Assert.Equal(files[i].Old, await File.ReadAllTextAsync(path, Ct));
            }
        }
        Assert.Equal([], Leftovers(folder));
    }
}
