using System.Text;
using Aronia.Cli.Output;

namespace Aronia.Cli.Skill;

/// <summary>An existing text file read as strict UTF-8, with the bytes and mode needed to rewrite it safely.</summary>
internal sealed record AgentFile(string Path, string ResolvedPath, string Text, bool HasBom, byte[] Bytes, UnixFileMode? Mode);

internal enum AgentWriteOutcome
{
    Written,
    Unchanged,
    Changed,
}

/// <summary>
/// Reading and writing the agent files (AGENTS.md, CLAUDE.md, SKILL.md and reference.md): strict UTF-8 with an
/// optional byte order mark kept, and writes through a temporary file in the resolved target's folder that are
/// renamed into place only when the target did not change meanwhile.
/// </summary>
internal static class AgentFiles
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

    /// <summary>A test seam that runs after the temporary file is written and before the target is re-read and renamed.</summary>
    internal static AsyncLocal<Func<string, Task>?> BeforeRenameHook { get; } = new();

    /// <summary>
    /// Reads an existing file as strict UTF-8, keeping its byte order mark and mode. Null when there is no file.
    /// Any other encoding is refused.
    /// </summary>
    public static AgentFile? Read(string path, string display)
    {
        var resolved = Resolve(path, display);
        if (!File.Exists(resolved))
        {
            return null;
        }
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(resolved);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new CliProblemException(new CliProblem("conflict", "unreadable",
                $"{display} could not be read: {e.Message} So nothing was written.",
                Hint: "Fix the file's permissions and run the command again."));
        }
        var hasBom = bytes.Length >= 3 && bytes[0] == Bom[0] && bytes[1] == Bom[1] && bytes[2] == Bom[2];
        var start = hasBom ? 3 : 0;
        string text;
        try
        {
            text = StrictUtf8.GetString(bytes, start, bytes.Length - start);
        }
        catch (DecoderFallbackException)
        {
            throw new CliProblemException(new CliProblem("conflict", "unsupportedEncoding",
                $"{display} is not UTF-8 text, so nothing was written.",
                Hint: "Save the file as UTF-8 and run the command again."));
        }
        var mode = OperatingSystem.IsWindows() ? (UnixFileMode?)null : File.GetUnixFileMode(resolved);
        return new AgentFile(path, resolved, text, hasBom, bytes, mode);
    }

    /// <summary>
    /// Refuses a target that can't be written before any file is written: a target that is a folder, an existing
    /// file that can't be opened for writing, a nearest existing parent that is a file instead of a folder, or a
    /// folder where no temporary file can be created and removed.
    /// </summary>
    public static void CheckWritable(AgentFile? file, string path, string display)
    {
        var resolved = file?.ResolvedPath ?? Resolve(path, display);
        if (Directory.Exists(resolved))
        {
            throw new CliProblemException(new CliProblem("conflict", "notWritable",
                $"{display} is a folder, so nothing was written.",
                Hint: "Remove or rename the folder and run the command again."));
        }
        if (file is not null)
        {
            try
            {
                using var stream = new FileStream(file.ResolvedPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                throw new CliProblemException(new CliProblem("conflict", "notWritable",
                    $"{display} is not writable, so nothing was written.",
                    Hint: "Make the file writable and run the command again."));
            }
        }
        var directory = Path.GetDirectoryName(resolved);
        while (directory is not null && !Directory.Exists(directory))
        {
            if (File.Exists(directory))
            {
                throw new CliProblemException(new CliProblem("conflict", "notWritable",
                    $"{display} can't be written: {directory} is a file, not a folder, so nothing was written.",
                    Hint: "Move or rename that file and run the command again."));
            }
            directory = Path.GetDirectoryName(directory);
        }
        if (directory is null)
        {
            throw new CliProblemException(new CliProblem("conflict", "notWritable",
                $"{display} has no folder to be written in, so nothing was written."));
        }
        var probe = Path.Combine(directory, $".aronia-write-check-{Guid.NewGuid():N}.tmp");
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.None))
            {
            }
            File.Delete(probe);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                if (File.Exists(probe))
                {
                    File.Delete(probe);
                }
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // Best effort: the probe was not an agent file.
            }
            throw new CliProblemException(new CliProblem("conflict", "notWritable",
                $"{display} can't be written: {directory} is not writable ({e.Message}), so nothing was written.",
                Hint: "Make the folder writable and run the command again."));
        }
    }

    /// <summary>A dangling symbolic link's target, or null when the path is not a dangling link.</summary>
    public static string? DanglingLinkTarget(string path)
    {
        try
        {
            var target = new FileInfo(path).LinkTarget;
            if (target is null)
            {
                return null;
            }
            var resolved = Resolve(path, path);
            return File.Exists(resolved) || Directory.Exists(resolved) ? null : target;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CliProblemException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes <paramref name="text"/> as UTF-8 (with a byte order mark when <paramref name="original"/> had one) to a
    /// temporary file in the resolved target's folder, keeps the original file mode, re-reads the target before the rename
    /// and returns <see cref="AgentWriteOutcome.Changed"/> without replacing it when it changed meanwhile. The temporary
    /// file is removed on failure. No cancellation token is taken: a write that has started runs to its rename or its
    /// failure, so an interrupt can never leave the target half written.
    /// </summary>
    public static async Task<AgentWriteOutcome> WriteAsync(
        string path, string display, string text, AgentFile? original)
    {
        var resolved = original?.ResolvedPath ?? Resolve(path, display);
        var bytes = Encode(original?.HasBom == true, text);
        if (original is not null && original.Bytes.AsSpan().SequenceEqual(bytes))
        {
            return AgentWriteOutcome.Unchanged;
        }
        var directory = Path.GetDirectoryName(resolved) ?? ".";
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Path.GetFileName(resolved)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            if (original?.Mode is { } mode && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temp, mode);
            }
            if (BeforeRenameHook.Value is { } hook)
            {
                await hook(temp).ConfigureAwait(false);
            }
            if (!IsUnchanged(resolved, original))
            {
                return AgentWriteOutcome.Changed;
            }
            File.Move(temp, resolved, overwrite: true);
            return AgentWriteOutcome.Written;
        }
        catch (Exception e) when (e is not CliProblemException)
        {
            throw new IOException($"Could not write {display}: {e.Message}", e);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Best effort: the original file was never touched.
            }
        }
    }

    private static string Resolve(string path, string display)
    {
        try
        {
            return RealPath.Of(path);
        }
        catch (IOException e)
        {
            throw new CliProblemException(new CliProblem("conflict", "symlinkLoop", $"Can't resolve {display}: {e.Message}"));
        }
    }

    private static byte[] Encode(bool hasBom, string text)
    {
        var body = StrictUtf8.GetBytes(text);
        if (!hasBom)
        {
            return body;
        }
        var bytes = new byte[Bom.Length + body.Length];
        Bom.CopyTo(bytes, 0);
        body.CopyTo(bytes, Bom.Length);
        return bytes;
    }

    private static bool IsUnchanged(string resolved, AgentFile? original)
    {
        if (original is null)
        {
            return !File.Exists(resolved);
        }
        if (!File.Exists(resolved))
        {
            return false;
        }
        try
        {
            return File.ReadAllBytes(resolved).AsSpan().SequenceEqual(original.Bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
