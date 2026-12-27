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
    [InlineData(false)]
    [InlineData(true)]
    public async Task Staging_one_path_twice_commits_the_last_content_once(bool existed)
    {
        var folder = TempDirectory();
        var path = Path.Combine(folder, "same.txt");
        if (existed)
        {
            await File.WriteAllTextAsync(path, "old", Ct);
        }
        using var batch = new FileBatch();
        var first = batch.StagePath(path);
        await File.WriteAllTextAsync(first, "first", Ct);
        var second = batch.StagePath(path);
        Assert.False(File.Exists(first));
        await File.WriteAllTextAsync(second, "second", Ct);

        batch.Commit(Ct);

        Assert.Equal("second", await File.ReadAllTextAsync(path, Ct));
        Assert.Equal([], Leftovers(folder));
        Assert.Single(Directory.GetFiles(folder, "*", SearchOption.TopDirectoryOnly));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_commit_after_staging_one_path_twice_restores_it_once(bool existed)
    {
        var folder = TempDirectory();
        var duplicate = Path.Combine(folder, "same.txt");
        if (existed)
        {
            await File.WriteAllTextAsync(duplicate, "old", Ct);
        }
        var blocked = Path.Combine(folder, "blocked.txt");
        using var batch = new FileBatch();
        var first = batch.StagePath(duplicate);
        await File.WriteAllTextAsync(first, "first", Ct);
        var second = batch.StagePath(duplicate);
        await File.WriteAllTextAsync(second, "second", Ct);
        var blockedTemp = batch.StagePath(blocked);
        await File.WriteAllTextAsync(blockedTemp, "blocked", Ct);
        Directory.CreateDirectory(blocked);
        var marker = Path.Combine(blocked, "keep.txt");
        await File.WriteAllTextAsync(marker, "keep", Ct);

        Assert.ThrowsAny<IOException>(() => batch.Commit(Ct));
        batch.Dispose();

        if (existed)
        {
            Assert.Equal("old", await File.ReadAllTextAsync(duplicate, Ct));
        }
        else
        {
            Assert.False(File.Exists(duplicate));
        }
        Assert.Equal("keep", await File.ReadAllTextAsync(marker, Ct));
        Assert.Equal([], Leftovers(folder));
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
    public async Task Writing_through_a_symlink_updates_its_target_and_keeps_the_link()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var folder = TempDirectory();
        var seed = Directory.CreateDirectory(Path.Combine(folder, "seed")).FullName;
        var target = Path.Combine(seed, "plan.yaml");
        await File.WriteAllTextAsync(target, "old", Ct);
        var link = Path.Combine(folder, "plan.yaml");
        File.CreateSymbolicLink(link, target);
        using var batch = new FileBatch();

        await batch.WriteTextAsync(link, "new", Ct);
        batch.Commit(Ct);

        Assert.NotNull(new FileInfo(link).LinkTarget);
        Assert.Equal("new", await File.ReadAllTextAsync(target, Ct));
        Assert.Equal("new", await File.ReadAllTextAsync(link, Ct));
        Assert.Equal([], Leftovers(folder));
    }

    [Fact]
    public async Task An_existing_files_unix_mode_is_kept()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var folder = TempDirectory();
        var path = Path.Combine(folder, "secret.yaml");
        await File.WriteAllTextAsync(path, "old", Ct);
        SetMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        using var batch = new FileBatch();

        await batch.WriteTextAsync(path, "new", Ct);
        batch.Commit(Ct);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Equal("new", await File.ReadAllTextAsync(path, Ct));
        Assert.Equal([], Leftovers(folder));
    }

    [Fact]
    public async Task A_long_file_name_is_staged_under_a_short_temporary_name()
    {
        var folder = TempDirectory();
        var name = string.Concat(Enumerable.Repeat("Ж", 95)) + ".png";
        var path = Path.Combine(folder, name);
        using var batch = new FileBatch();

        await batch.WriteTextAsync(path, "content", Ct);
        batch.Commit(Ct);

        Assert.Equal("content", await File.ReadAllTextAsync(path, Ct));
        Assert.Equal([], Leftovers(folder));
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
