using System.Text;
using Aronia.Cli.Skill;

namespace Aronia.Cli.Tests;

/// <summary>
/// The shared reader and writer for agent files: strict UTF-8 with a kept byte order mark, the file mode kept, a
/// temporary file beside the resolved target, and a rename skipped when the target changed meanwhile.
/// </summary>
public sealed class AgentFilesTests
{
    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

    private static string TempFolder() => Directory.CreateTempSubdirectory("aronia-agent-files-").FullName;

    [Fact]
    public void Read_keeps_a_byte_order_mark_and_refuses_other_encodings()
    {
        var folder = TempFolder();
        try
        {
            var bomPath = Path.Combine(folder, "AGENTS.md");
            var withBom = Bom.Concat(Encoding.UTF8.GetBytes("# Notes\n")).ToArray();
            File.WriteAllBytes(bomPath, withBom);
            var file = AgentFiles.Read(bomPath, "AGENTS.md")!;
            Assert.True(file.HasBom);
            Assert.Equal("# Notes\n", file.Text);
            Assert.Equal(withBom, file.Bytes);

            var latin1 = Path.Combine(folder, "latin1.md");
            File.WriteAllBytes(latin1, Encoding.Latin1.GetBytes("# Caf\u00e9\n"));
            var latin1Error = Assert.Throws<CliProblemException>(() => AgentFiles.Read(latin1, "latin1.md"));
            Assert.Equal("unsupportedEncoding", latin1Error.Problem.Reason);

            var utf16 = Path.Combine(folder, "utf16.md");
            File.WriteAllBytes(utf16, Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("# Notes\n")).ToArray());
            var utf16Error = Assert.Throws<CliProblemException>(() => AgentFiles.Read(utf16, "utf16.md"));
            Assert.Equal("unsupportedEncoding", utf16Error.Problem.Reason);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Write_keeps_the_byte_order_mark_and_mode_and_uses_a_temp_file_beside_the_target()
    {
        var folder = TempFolder();
        try
        {
            var path = Path.Combine(folder, "AGENTS.md");
            File.WriteAllBytes(path, Bom.Concat(Encoding.UTF8.GetBytes("old\n")).ToArray());
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, mode);
            }
            var original = AgentFiles.Read(path, "AGENTS.md")!;
            string? tempSeen = null;
            AgentWriteOutcome outcome;
            try
            {
                AgentFiles.BeforeRenameHook.Value = temp =>
                {
                    tempSeen = temp;
                    Assert.True(File.Exists(temp));
                    Assert.Equal(Path.GetDirectoryName(path), Path.GetDirectoryName(temp));
                    return Task.CompletedTask;
                };
                outcome = await AgentFiles.WriteAsync(path, "AGENTS.md", "new\n", original);
            }
            finally
            {
                AgentFiles.BeforeRenameHook.Value = null;
            }
            Assert.Equal(AgentWriteOutcome.Written, outcome);
            Assert.NotNull(tempSeen);
            Assert.Equal(Bom.Concat(Encoding.UTF8.GetBytes("new\n")).ToArray(), File.ReadAllBytes(path));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(mode, File.GetUnixFileMode(path));
            }
            Assert.Empty(Directory.EnumerateFiles(folder, "*.tmp"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_failing_write_leaves_the_original_intact_and_removes_the_temporary_file()
    {
        var folder = TempFolder();
        try
        {
            var path = Path.Combine(folder, "AGENTS.md");
            File.WriteAllText(path, "the original\n");
            var original = AgentFiles.Read(path, "AGENTS.md")!;

            IOException error;
            try
            {
                AgentFiles.BeforeRenameHook.Value = _ => throw new IOException("interrupted");
                error = await Assert.ThrowsAsync<IOException>(() => AgentFiles.WriteAsync(path, "AGENTS.md", "the replacement\n", original));
            }
            finally
            {
                AgentFiles.BeforeRenameHook.Value = null;
            }

            Assert.Contains("AGENTS.md", error.Message, StringComparison.Ordinal);
            Assert.Equal(Encoding.UTF8.GetBytes("the original\n"), File.ReadAllBytes(path));
            Assert.Equal(new[] { "AGENTS.md" }, Directory.EnumerateFiles(folder).Select(Path.GetFileName).ToArray());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Write_skips_the_rename_when_the_target_changed_after_it_was_read()
    {
        var folder = TempFolder();
        try
        {
            var path = Path.Combine(folder, "AGENTS.md");
            File.WriteAllText(path, "the original\n");
            var original = AgentFiles.Read(path, "AGENTS.md")!;

            AgentWriteOutcome outcome;
            try
            {
                AgentFiles.BeforeRenameHook.Value = _ =>
                {
                    File.WriteAllText(path, "edited meanwhile\n");
                    return Task.CompletedTask;
                };
                outcome = await AgentFiles.WriteAsync(path, "AGENTS.md", "the replacement\n", original);
            }
            finally
            {
                AgentFiles.BeforeRenameHook.Value = null;
            }

            Assert.Equal(AgentWriteOutcome.Changed, outcome);
            Assert.Equal("edited meanwhile\n", File.ReadAllText(path));
            Assert.Equal(new[] { "AGENTS.md" }, Directory.EnumerateFiles(folder).Select(Path.GetFileName).ToArray());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_new_file_is_created_without_a_byte_order_mark_and_identical_bytes_are_unchanged()
    {
        var folder = TempFolder();
        try
        {
            var path = Path.Combine(folder, "nested", "AGENTS.md");
            Assert.Equal(AgentWriteOutcome.Written, await AgentFiles.WriteAsync(path, "AGENTS.md", "new\n", null));
            Assert.Equal(Encoding.UTF8.GetBytes("new\n"), File.ReadAllBytes(path));
            var original = AgentFiles.Read(path, "AGENTS.md")!;
            Assert.Equal(AgentWriteOutcome.Unchanged, await AgentFiles.WriteAsync(path, "AGENTS.md", "new\n", original));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void CheckWritable_refuses_a_folder_target_and_a_file_parent()
    {
        var folder = TempFolder();
        try
        {
            var asFolder = Directory.CreateDirectory(Path.Combine(folder, "AGENTS.md")).FullName;
            var folderError = Assert.Throws<CliProblemException>(() => AgentFiles.CheckWritable(null, asFolder, "AGENTS.md"));
            Assert.Equal("notWritable", folderError.Problem.Reason);
            Assert.Contains("is a folder", folderError.Problem.Message, StringComparison.Ordinal);

            var parentFile = Path.Combine(folder, ".agents");
            File.WriteAllText(parentFile, "not a folder");
            var parentError = Assert.Throws<CliProblemException>(() => AgentFiles.CheckWritable(
                null, Path.Combine(parentFile, "skills", "aronia", "SKILL.md"), ".agents/skills/aronia/SKILL.md"));
            Assert.Equal("notWritable", parentError.Problem.Reason);
            Assert.Contains("is a file, not a folder", parentError.Problem.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void CheckWritable_probes_the_nearest_existing_parent_with_a_temporary_file_and_leaves_none()
    {
        var folder = TempFolder();
        try
        {
            AgentFiles.CheckWritable(null, Path.Combine(folder, "not", "yet", "AGENTS.md"), "AGENTS.md");
            Assert.Empty(Directory.EnumerateFileSystemEntries(folder));

            if (OperatingSystem.IsWindows() || Environment.UserName == "root")
            {
                return;
            }
            var locked = Directory.CreateDirectory(Path.Combine(folder, "locked")).FullName;
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
            try
            {
                var error = Assert.Throws<CliProblemException>(() => AgentFiles.CheckWritable(null, Path.Combine(locked, "SKILL.md"), "locked/SKILL.md"));
                Assert.Equal("notWritable", error.Problem.Reason);
                Assert.Empty(Directory.EnumerateFileSystemEntries(locked));
            }
            finally
            {
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
