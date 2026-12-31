using System.Text;

namespace Aronia.Cli;

/// <summary>
/// The CLI's standard input, output and error: a stream redirected to a pipe or a file is UTF-8 without a byte order
/// mark, on every platform. A terminal keeps its own encoding and the console's own reader or writer, so nothing
/// changes for the person at it.
/// </summary>
internal static class ConsoleStreams
{
    /// <summary>UTF-8 without a byte order mark: the encoding of every redirected standard stream.</summary>
    internal static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Opens the standard streams: each redirected one is UTF-8 without a byte order mark, and each terminal one is
    /// the console's own. If opening a redirected stream fails, the console's is used rather than ending the CLI at
    /// startup.
    /// </summary>
    internal static (TextReader In, TextWriter Out, TextWriter Error) Open(
        bool inputRedirected,
        bool outputRedirected,
        bool errorRedirected,
        Func<TextReader> terminalIn,
        Func<TextWriter> terminalOut,
        Func<TextWriter> terminalError,
        Func<Stream> openIn,
        Func<Stream> openOut,
        Func<Stream> openError) =>
    (
        Reader(inputRedirected, terminalIn, openIn),
        Writer(outputRedirected, terminalOut, openOut),
        Writer(errorRedirected, terminalError, openError)
    );

    /// <summary>Standard output or error: a UTF-8 writer without a byte order mark when redirected, the console's own writer on a terminal.</summary>
    internal static TextWriter Writer(bool redirected, Func<TextWriter> terminal, Func<Stream> open)
    {
        if (!redirected)
        {
            return terminal();
        }
        try
        {
            return CreateWriter(open());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return terminal();
        }
    }

    /// <summary>A flushed, thread-safe writer over a redirected stream: UTF-8 without a byte order mark.</summary>
    internal static TextWriter CreateWriter(Stream stream) =>
        TextWriter.Synchronized(new StreamWriter(stream, Utf8NoBom, bufferSize: 256, leaveOpen: true) { AutoFlush = true });

    /// <summary>
    /// Standard input: a UTF-8 reader when redirected (a byte order mark, if one is there, is dropped), the console's
    /// own reader on a terminal.
    /// </summary>
    internal static TextReader Reader(bool redirected, Func<TextReader> terminal, Func<Stream> open)
    {
        if (!redirected)
        {
            return terminal();
        }
        try
        {
            return CreateReader(open());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return terminal();
        }
    }

    /// <summary>A thread-safe UTF-8 reader over a redirected stream, dropping a byte order mark if one is there.</summary>
    internal static TextReader CreateReader(Stream stream) =>
        TextReader.Synchronized(new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true));
}
