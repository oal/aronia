namespace Aronia.Cli.Output;

/// <summary>Values quoted for the shell a printed command is pasted into.</summary>
internal static class ShellText
{
    private const string Plain = "-_./:=@+,";

    /// <summary>
    /// The value quoted for this machine's shell: single quotes on Unix, double quotes in Windows' PowerShell and cmd.
    /// </summary>
    public static string Quote(string argument) => Quote(argument, OperatingSystem.IsWindows());

    /// <summary>The same for a word of a whole command line.</summary>
    public static string QuoteWords(string argument) => Quote(argument, OperatingSystem.IsWindows());

    internal static string Quote(string argument, bool windows)
    {
        if (argument.Length > 0
            && argument.All(c => char.IsAsciiLetterOrDigit(c) || Plain.Contains(c, StringComparison.Ordinal)))
        {
            return argument;
        }
        if (!windows)
        {
            return $"'{argument.Replace("'", "'\\''", StringComparison.Ordinal)}'";
        }
        // Inside PowerShell double quotes, `$`, a backtick and a double quote are escaped with a backtick, so
        // `$HOME` is pasted literally instead of expanded. cmd.exe has no escape shared with PowerShell for
        // these: an argument with one of them is safe in PowerShell, not in cmd.
        var escaped = argument
            .Replace("`", "``", StringComparison.Ordinal)
            .Replace("$", "`$", StringComparison.Ordinal)
            .Replace("\"", "`\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    /// <summary>
    /// The <c>cd</c> step for a folder. On Unix a folder name that starts with a dash needs <c>--</c> first, or
    /// <c>cd</c> reads it as an option.
    /// </summary>
    public static string ChangeDirectory(string path) =>
        !OperatingSystem.IsWindows() && path.StartsWith('-') ? $"cd -- {Quote(path)}" : $"cd {Quote(path)}";
}
