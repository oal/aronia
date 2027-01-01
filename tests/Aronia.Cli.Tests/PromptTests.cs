using Aronia.Cli.Output;

namespace Aronia.Cli.Tests;

/// <summary>The hand-written prompt: the key-mode decision, redrawing after a resize and the line fallback's layout.</summary>
public sealed class PromptTests
{
    [Fact]
    public void Key_mode_is_not_used_on_a_dumb_terminal_or_when_the_terminal_refuses()
    {
        using var mode = new MemoryStream();

        Assert.Null(TerminalConfig.BeginKeys(isDumb: true, () => throw new InvalidOperationException("A dumb terminal never enters key mode.")));
        Assert.Null(TerminalConfig.BeginKeys(isDumb: false, () => null));
        Assert.Same(mode, TerminalConfig.BeginKeys(isDumb: false, () => mode));
    }

    [Fact]
    public async Task A_resized_terminal_moves_up_by_the_lines_rewrapped_at_the_new_width()
    {
        using var cli = new CliHarness();
        cli.EnvironmentVariables["TERM"] = "xterm-256color";
        cli.EnvironmentVariables["NO_COLOR"] = "1";
        var width = 100;
        cli.TerminalWidth = () => width;
        var keys = new Queue<KeyStroke>([KeyStroke.Of(PromptKey.Down), KeyStroke.Of(PromptKey.Enter)]);
        cli.ReadKey = _ =>
        {
            width = 20;
            return Task.FromResult<KeyStroke?>(keys.Dequeue());
        };
        using var error = new StringWriter();
        var context = cli.Context(TextWriter.Null, error, terminal: true, input: new StringReader(""));
        var prompt = new Prompt(context);
        var description = new string('d', 10);

        var chosen = await prompt.AskChoiceAsync("Q", [new PromptChoice("a", "a", description)], 0, TestContext.Current.CancellationToken);

        Assert.Equal("a", chosen.Value);
        var drawn = new[]
        {
            "? Q",
            "> 1) a",
            "    " + description,
            "  Arrow keys or j/k move, 1-1 picks, Enter chooses, Ctrl+C cancels.",
        };
        // Prompt lines wrap one column short of the width, so a full row never breaks a redraw on Windows.
        var wrapWidth = 20 - 1;
        var expected = drawn.Sum(line => Math.Max(1, (line.Length + wrapWidth - 1) / wrapWidth));
        Assert.True(expected > drawn.Length, "The test needs the block to take more rows at the new width.");
        Assert.Contains($"\x1b[{expected}A", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_canceled_key_read_ends_at_once_and_the_abandoned_key_is_read_next()
    {
        using var release = new ManualResetEventSlim(false);
        var calls = 0;
        var reader = new ConsoleKeyReader(() =>
        {
            Interlocked.Increment(ref calls);
            release.Wait();
            return new ConsoleKeyInfo('k', ConsoleKey.K, false, false, false);
        });
        using var cancel = new CancellationTokenSource();
        var first = reader.ReadAsync(cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            first.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        release.Set();
        var key = await reader.ReadAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(KeyStroke.Ch('k'), key);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_key_that_finishes_while_abandoned_is_given_to_the_next_read()
    {
        using var release = new ManualResetEventSlim(false);
        var calls = 0;
        var reader = new ConsoleKeyReader(() =>
        {
            Interlocked.Increment(ref calls);
            release.Wait();
            return new ConsoleKeyInfo('m', ConsoleKey.M, false, false, false);
        });
        using var cancel = new CancellationTokenSource();
        var first = reader.ReadAsync(cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            first.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        release.Set();
        // Let the abandoned read finish before the next prompt starts.
        await Task.Delay(50, TestContext.Current.CancellationToken);

        var key = await reader.ReadAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(KeyStroke.Ch('m'), key);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_choice_description_in_the_line_fallback_is_on_its_own_wrapped_line()
    {
        using var cli = new CliHarness();
        cli.EnvironmentVariables["TERM"] = "xterm-256color";
        var reads = 0;
        cli.ReadKey = _ =>
        {
            reads++;
            return Task.FromResult<KeyStroke?>(KeyStroke.Of(PromptKey.Down));
        };
        cli.EnterKeyMode = () => null;
        using var error = new StringWriter();
        var context = cli.Context(TextWriter.Null, error, terminal: true, input: new StringReader("1\n"));
        var prompt = new Prompt(context);

        var chosen = await prompt.AskChoiceAsync("Which?", [new PromptChoice("tanstack", "tanstack", "TanStack Start: a description")], 0, TestContext.Current.CancellationToken);

        Assert.Equal("tanstack", chosen.Value);
        Assert.Equal(0, reads);
        Assert.Contains("  1) tanstack\n", error.ToString(), StringComparison.Ordinal);
        Assert.Contains("    TanStack Start: a description\n", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("tanstack: TanStack Start", error.ToString(), StringComparison.Ordinal);
    }
}
