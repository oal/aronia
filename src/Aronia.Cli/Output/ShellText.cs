namespace Aronia.Cli.Output;

/// <summary>Values quoted for the shell a printed command is pasted into.</summary>
internal static class ShellText
{
    private const string Plain = "-_./:=@+,";

    /// <summary>
    /// The value quoted for this machine's shell, and quoted too when it starts with a dash so it isn't read as an
    /// option: single quotes on Unix, double quotes in Windows' cmd.
    /// </summary>
    public static string Quote(string argument) => Quote(argument, OperatingSystem.IsWindows(), quoteLeadingDash: true);

    /// <summary>The same for a word of a whole command line, where options keep their leading dashes.</summary>
    public static string QuoteWords(string argument) => Quote(argument, OperatingSystem.IsWindows(), quoteLeadingDash: false);

    internal static string Quote(string argument, bool windows, bool quoteLeadingDash)
    {
        if (argument.Length > 0
            && !(quoteLeadingDash && argument.StartsWith('-'))
            && argument.All(c => char.IsAsciiLetterOrDigit(c) || Plain.Contains(c, StringComparison.Ordinal)))
        {
            return argument;
        }
        return windows
            ? $"\"{argument.Replace("\"", "\\\"", StringComparison.Ordinal)}\""
            : $"'{argument.Replace("'", "'\\''", StringComparison.Ordinal)}'";
    }

    /// <summary>
    /// The <c>cd</c> step for a folder. On Unix a folder name that starts with a dash needs <c>--</c> first, or
    /// <c>cd</c> reads it as an option.
    /// </summary>
    public static string ChangeDirectory(string path) =>
        !OperatingSystem.IsWindows() && path.StartsWith('-') ? $"cd -- {Quote(path)}" : $"cd {Quote(path)}";
}
