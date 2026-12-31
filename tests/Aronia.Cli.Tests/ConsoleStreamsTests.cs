using System.Text;

namespace Aronia.Cli.Tests;

/// <summary>
/// The standard streams' encodings (GitHub issue #1121): redirected stdout, stderr and stdin are UTF-8 without a byte
/// order mark, and a terminal keeps its own reader and writers.
/// </summary>
public sealed class ConsoleStreamsTests
{
    private static readonly byte[] OslosChars = [0xC3, 0xA6, 0xC3, 0xB8, 0xC3, 0xA5];

    [Fact]
    public void Utf8_no_bom_is_utf8_without_a_preamble()
    {
        var encoding = ConsoleStreams.Utf8NoBom;

        Assert.Equal(65001, encoding.CodePage);
        Assert.Equal("utf-8", encoding.WebName);
        Assert.Empty(encoding.GetPreamble());
        Assert.Equal(OslosChars, encoding.GetBytes("æøå"));
    }

    [Fact]
    public void A_redirected_writer_writes_utf8_without_a_byte_order_mark_and_flushes()
    {
        using var stream = new MemoryStream();
        var writer = ConsoleStreams.Writer(
            redirected: true,
            terminal: () => throw new InvalidOperationException("a terminal writer must not be used"),
            open: () => stream);

        writer.Write("æøå");

        Assert.Equal("utf-8", writer.Encoding.WebName);
        Assert.Empty(writer.Encoding.GetPreamble());
        Assert.Equal(OslosChars, stream.ToArray());
    }

    [Fact]
    public void A_terminal_writer_is_left_as_it_is()
    {
        var terminal = new StringWriter();
        var writer = ConsoleStreams.Writer(
            redirected: false,
            terminal: () => terminal,
            open: () => throw new InvalidOperationException("a redirected stream must not be opened"));

        Assert.Same(terminal, writer);
        writer.Write("æøå");
        Assert.Equal("æøå", terminal.ToString());
        Assert.Equal(Encoding.Unicode.CodePage, terminal.Encoding.CodePage);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public void Each_redirected_stream_is_utf8_and_each_terminal_keeps_its_own(bool input, bool output, bool error)
    {
        using var inputBytes = new MemoryStream(Encoding.UTF8.GetBytes("æøå"));
        using var outputBytes = new MemoryStream();
        using var errorBytes = new MemoryStream();
        var terminalIn = new StringReader("terminal input");
        var terminalOut = new StringWriter();
        var terminalError = new StringWriter();
        var opened = new List<string>();
        var streams = ConsoleStreams.Open(
            input,
            output,
            error,
            () => terminalIn,
            () => terminalOut,
            () => terminalError,
            () =>
            {
                opened.Add("in");
                return inputBytes;
            },
            () =>
            {
                opened.Add("out");
                return outputBytes;
            },
            () =>
            {
                opened.Add("error");
                return errorBytes;
            });

        Assert.Equal(input, opened.Contains("in"));
        Assert.Equal(output, opened.Contains("out"));
        Assert.Equal(error, opened.Contains("error"));

        if (input)
        {
            Assert.NotSame(terminalIn, streams.In);
            Assert.Equal("æøå", streams.In.ReadToEnd());
        }
        else
        {
            Assert.Same(terminalIn, streams.In);
            Assert.Equal("terminal input", streams.In.ReadToEnd());
        }

        WriteAndCheck(output, streams.Out, terminalOut, outputBytes);
        WriteAndCheck(error, streams.Error, terminalError, errorBytes);
    }

    private static void WriteAndCheck(bool redirected, TextWriter writer, StringWriter terminal, MemoryStream bytes)
    {
        if (redirected)
        {
            Assert.NotSame(terminal, writer);
            writer.Write("æøå");
            Assert.Equal("utf-8", writer.Encoding.WebName);
            Assert.Empty(writer.Encoding.GetPreamble());
            Assert.Equal(OslosChars, bytes.ToArray());
        }
        else
        {
            Assert.Same(terminal, writer);
            writer.Write("æøå");
            Assert.Equal("æøå", terminal.ToString());
        }
    }

    [Fact]
    public void A_redirected_reader_reads_utf8_without_a_byte_order_mark_and_drops_one_that_is_there()
    {
        byte[][] inputs = [OslosChars, [0xEF, 0xBB, 0xBF, .. OslosChars]];
        foreach (var bytes in inputs)
        {
            using var stream = new MemoryStream(bytes);
            var reader = ConsoleStreams.Reader(
                redirected: true,
                terminal: () => throw new InvalidOperationException("a terminal reader must not be used"),
                open: () => stream);

            Assert.Equal("æøå", reader.ReadToEnd());
        }
    }

    [Fact]
    public void A_terminal_reader_is_left_as_it_is()
    {
        var terminal = new StringReader("terminal input");
        var reader = ConsoleStreams.Reader(
            redirected: false,
            terminal: () => terminal,
            open: () => throw new InvalidOperationException("a redirected stream must not be opened"));

        Assert.Same(terminal, reader);
        Assert.Equal("terminal input", reader.ReadToEnd());
    }

    [Fact]
    public void A_redirected_stream_that_cannot_be_opened_falls_back_to_the_console()
    {
        foreach (var exception in new Exception[] { new IOException("no console"), new UnauthorizedAccessException("no access"), new NotSupportedException("not supported") })
        {
            var terminalIn = new StringReader("in");
            var terminalOut = new StringWriter();
            var terminalError = new StringWriter();

            Assert.Same(terminalIn, ConsoleStreams.Reader(true, () => terminalIn, () => throw exception));
            Assert.Same(terminalOut, ConsoleStreams.Writer(true, () => terminalOut, () => throw exception));
            Assert.Same(terminalError, ConsoleStreams.Writer(true, () => terminalError, () => throw exception));
        }
    }
}
