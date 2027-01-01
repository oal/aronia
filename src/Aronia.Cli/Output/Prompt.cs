using System.Globalization;
using System.Text;

namespace Aronia.Cli.Output;

/// <summary>A key an interactive prompt reads.</summary>
internal enum PromptKey
{
    /// <summary>A key the prompt ignores.</summary>
    None,
    Up,
    Down,
    Left,
    Right,
    Enter,
    Escape,
    Backspace,
    Tab,

    /// <summary>Ctrl+U: clear the text prompt's line.</summary>
    ClearLine,

    /// <summary>Ctrl+W: delete the last word of the text prompt's line.</summary>
    DeleteWord,

    /// <summary>Ctrl+C: cancel the command, restore the cursor and exit 130.</summary>
    Cancel,

    /// <summary>A typed character, in a text prompt or a letter in a choice prompt.</summary>
    Character,
}

/// <summary>One key: a named key, or a character typed.</summary>
internal readonly record struct KeyStroke(PromptKey Key, char Character = '\0')
{
    public static KeyStroke Of(PromptKey key) => new(key);

    public static KeyStroke Ch(char character) => new(PromptKey.Character, character);
}

/// <summary>What a prompt reads from the terminal when CliContext leaves its default key reader and width in place.</summary>
internal static class TerminalConfig
{
    /// <summary>
    /// One key from the console, with echo turned off. Null when the input isn't a terminal or can't be read, so the
    /// prompt falls back to a numbered list and a typed line.
    /// </summary>
    public static async Task<KeyStroke?> ReadKeyAsync(CancellationToken cancellationToken)
    {
        if (Console.IsInputRedirected)
        {
            return null;
        }
        try
        {
            var key = await Task.Run(() => Console.ReadKey(intercept: true), cancellationToken).ConfigureAwait(false);
            return Convert(key);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            return null;
        }
    }

    internal static KeyStroke Convert(ConsoleKeyInfo key)
    {
        if (key.KeyChar == '\u0003' || (key.Key == ConsoleKey.C && key.Modifiers.HasFlag(ConsoleModifiers.Control)))
        {
            return KeyStroke.Of(PromptKey.Cancel);
        }
        if (key.KeyChar == '\u0015' || (key.Key == ConsoleKey.U && key.Modifiers.HasFlag(ConsoleModifiers.Control)))
        {
            return KeyStroke.Of(PromptKey.ClearLine);
        }
        if (key.KeyChar == '\u0017' || (key.Key == ConsoleKey.W && key.Modifiers.HasFlag(ConsoleModifiers.Control)))
        {
            return KeyStroke.Of(PromptKey.DeleteWord);
        }
        return key.Key switch
        {
            ConsoleKey.UpArrow => KeyStroke.Of(PromptKey.Up),
            ConsoleKey.DownArrow => KeyStroke.Of(PromptKey.Down),
            ConsoleKey.LeftArrow => KeyStroke.Of(PromptKey.Left),
            ConsoleKey.RightArrow => KeyStroke.Of(PromptKey.Right),
            ConsoleKey.Enter => KeyStroke.Of(PromptKey.Enter),
            ConsoleKey.Escape => KeyStroke.Of(PromptKey.Escape),
            ConsoleKey.Backspace => KeyStroke.Of(PromptKey.Backspace),
            ConsoleKey.Tab => KeyStroke.Of(PromptKey.Tab),
            _ => key.KeyChar == '\0' ? KeyStroke.Of(PromptKey.None) : KeyStroke.Ch(key.KeyChar),
        };
    }

    public static int DefaultWidth()
    {
        try
        {
            if (!Console.IsOutputRedirected && Console.WindowWidth > 0)
            {
                return Console.WindowWidth;
            }
        }
        catch (IOException)
        {
            // No terminal to ask.
        }
        return 80;
    }

    /// <summary>
    /// Turns Ctrl+C into an ordinary key while a prompt runs: ReadKey then returns it as
    /// <see cref="PromptKey.Cancel"/>, so the prompt clears itself, shows the cursor again and exits 130. Without
    /// this the terminal's SIGINT ends the process with the cursor still hidden.
    /// </summary>
    public static IDisposable? EnterKeyMode()
    {
        if (Console.IsInputRedirected)
        {
            return null;
        }
        try
        {
            var previous = Console.TreatControlCAsInput;
            Console.TreatControlCAsInput = true;
            return new KeyMode(previous);
        }
        catch (Exception e) when (e is IOException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    private sealed class KeyMode(bool treatControlCAsInput) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                Console.TreatControlCAsInput = treatControlCAsInput;
            }
            catch (Exception e) when (e is IOException or PlatformNotSupportedException)
            {
                // The terminal is gone; nothing left to restore.
            }
        }
    }
}

/// <summary>One choice of a prompt: what it means, how it is shown, and what it does.</summary>
internal sealed record PromptChoice(string Value, string Label, string Description);

/// <summary>
/// Small, hand-written terminal prompts for interactive commands: a list moved with arrow keys (also j/k and digits),
/// Enter to choose, a description of the selected choice and one collapsed line with the answer after. It is not
/// full-screen. When TERM=dumb or keys can't be read, it falls back to a numbered list and a typed line. Key reading
/// goes through CliContext, so tests script it.
/// </summary>
internal sealed class Prompt(CliContext context)
{
    private readonly CliContext _context = context;
    private int _blockLines;
    private bool _cursorHidden;

    private TextWriter Error => _context.Error;

    public static CliProblemException Canceled() => new(new CliProblem("cancelled", "cancelled", "Canceled."));

    private bool IsDumb => string.Equals(_context.GetEnvironmentVariable("TERM"), "dumb", StringComparison.OrdinalIgnoreCase);

    /// <summary>Cursor movement and redrawing need a terminal that understands ANSI sequences; a dumb one gets plain lines.</summary>
    private bool Ansi => !IsDumb;

    private bool UsesKeys => Ansi && _context.ReadKey is not null;

    /// <summary>Color is used only when NO_COLOR is unset and the terminal isn't dumb; the markers say the same without it.</summary>
    private bool Color => Ansi && string.IsNullOrEmpty(_context.GetEnvironmentVariable("NO_COLOR"));

    private int Width
    {
        get
        {
            if (int.TryParse(_context.GetEnvironmentVariable("COLUMNS"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var columns) && columns > 0)
            {
                return Math.Min(columns, 1000);
            }
            try
            {
                return Math.Clamp(_context.TerminalWidth(), 1, 1000);
            }
            catch (Exception e) when (e is IOException or PlatformNotSupportedException)
            {
                return 80;
            }
        }
    }

    private sealed record Line(string Text, string? Style = null);

    /// <summary>
    /// Asks for a text value. The typed line echoes the value, reads Backspace and Enter, and cancels on Ctrl+C.
    /// <paramref name="initial"/> is used when Enter is pressed with nothing typed, and
    /// <paramref name="validate"/> returns an error to show instead of accepting the value.
    /// </summary>
    public async Task<string> AskTextAsync(string question, string initial, Func<string, string?>? validate, CancellationToken cancellationToken,
        string? initialError = null, Func<string, string?>? suggest = null)
    {
        if (!UsesKeys)
        {
            return await AskTextByLineAsync(question, initial, validate, cancellationToken, initialError, suggest).ConfigureAwait(false);
        }
        using var keyMode = _context.EnterKeyMode();
        try
        {
            HideCursor();
            var text = new StringBuilder(initial);
            string? error = initialError;
            while (true)
            {
                var lines = new List<Line> { new($"? {question} {text}█", "1;36") };
                if (error is not null)
                {
                    lines.Add(new Line("  " + error, "31"));
                }
                Update([.. lines]);
                var key = await _context.ReadKey!(cancellationToken).ConfigureAwait(false);
                if (key is null)
                {
                    ClearBlock();
                    return await AskTextByLineAsync(question, text.ToString(), validate, cancellationToken, error, suggest).ConfigureAwait(false);
                }
                switch (key.Value.Key)
                {
                    case PromptKey.Cancel:
                        ClearBlock();
                        throw Canceled();
                    case PromptKey.Backspace:
                        if (text.Length > 0)
                        {
                            text.Length--;
                        }
                        error = null;
                        break;
                    case PromptKey.ClearLine:
                        text.Clear();
                        error = null;
                        break;
                    case PromptKey.DeleteWord:
                        while (text.Length > 0 && char.IsWhiteSpace(text[^1]))
                        {
                            text.Length--;
                        }
                        while (text.Length > 0 && !char.IsWhiteSpace(text[^1]))
                        {
                            text.Length--;
                        }
                        error = null;
                        break;
                    case PromptKey.Enter:
                        var value = text.ToString();
                        if (validate?.Invoke(value) is { } problem)
                        {
                            error = problem;
                            if (suggest?.Invoke(value) is { Length: > 0 } replacement)
                            {
                                text.Clear();
                                text.Append(replacement);
                            }
                            break;
                        }
                        Collapse($"? {question} {value}");
                        return value;
                    case PromptKey.Character:
                        if (!char.IsControl(key.Value.Character))
                        {
                            text.Append(key.Value.Character);
                            error = null;
                        }
                        break;
                }
            }
        }
        finally
        {
            ShowCursor();
        }
    }

    private async Task<string> AskTextByLineAsync(string question, string initial, Func<string, string?>? validate, CancellationToken cancellationToken,
        string? initialError, Func<string, string?>? suggest)
    {
        if (initialError is not null)
        {
            Error.WriteLine("  " + initialError);
            Error.Flush();
        }
        while (true)
        {
            Error.Write($"? {question}{(initial.Length > 0 ? $" [{initial}]" : "")}: ");
            Error.Flush();
            var line = await _context.ReadAnswerAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                throw Canceled();
            }
            var value = line.Trim().Length == 0 ? initial : line.Trim();
            if (validate?.Invoke(value) is { } problem)
            {
                Error.WriteLine();
                Error.WriteLine($"  {problem}");
                if (suggest?.Invoke(value) is { Length: > 0 } replacement)
                {
                    initial = replacement;
                }
                Error.Flush();
                continue;
            }
            Error.WriteLine();
            Error.Flush();
            return value;
        }
    }

    /// <summary>
    /// Asks the user to choose one of <paramref name="choices"/>, starting at <paramref name="defaultIndex"/>.
    /// Up/Left and k move back, Down/Right and j move forward (wrapping), a digit moves to that choice, and Enter
    /// chooses.
    /// </summary>
    public async Task<PromptChoice> AskChoiceAsync(string question, IReadOnlyList<PromptChoice> choices, int defaultIndex, CancellationToken cancellationToken)
    {
        if (choices.Count == 0)
        {
            throw new ArgumentException("A prompt needs at least one choice.", nameof(choices));
        }
        defaultIndex = Math.Clamp(defaultIndex, 0, choices.Count - 1);
        if (!UsesKeys)
        {
            return await AskChoiceByLineAsync(question, choices, defaultIndex, cancellationToken).ConfigureAwait(false);
        }
        using var keyMode = _context.EnterKeyMode();
        try
        {
            HideCursor();
            var selected = defaultIndex;
            while (true)
            {
                var lines = new List<Line> { new($"? {question}", "1;36") };
                for (var i = 0; i < choices.Count; i++)
                {
                    var marker = i == selected ? "> " : "  ";
                    lines.Add(new Line($"{marker}{i + 1}) {choices[i].Label}", i == selected ? "1;36" : null));
                }
                if (choices[selected].Description is { Length: > 0 } description)
                {
                    lines.Add(new Line("    " + description, "2"));
                }
                lines.Add(new Line($"  Arrow keys or j/k move, 1-{choices.Count} picks, Enter chooses, Ctrl+C cancels.", "2"));
                Update([.. lines]);

                var key = await _context.ReadKey!(cancellationToken).ConfigureAwait(false);
                if (key is null)
                {
                    ClearBlock();
                    return await AskChoiceByLineAsync(question, choices, selected, cancellationToken).ConfigureAwait(false);
                }
                switch (key.Value.Key)
                {
                    case PromptKey.Cancel:
                        ClearBlock();
                        throw Canceled();
                    case PromptKey.Up:
                    case PromptKey.Left:
                        selected = (selected + choices.Count - 1) % choices.Count;
                        break;
                    case PromptKey.Down:
                    case PromptKey.Right:
                        selected = (selected + 1) % choices.Count;
                        break;
                    case PromptKey.Enter:
                        Collapse($"? {question} {choices[selected].Label}");
                        return choices[selected];
                    case PromptKey.Character:
                        switch (key.Value.Character)
                        {
                            case 'j':
                                selected = (selected + 1) % choices.Count;
                                break;
                            case 'k':
                                selected = (selected + choices.Count - 1) % choices.Count;
                                break;
                            case >= '1' and <= '9' when key.Value.Character - '1' < choices.Count:
                                selected = key.Value.Character - '1';
                                break;
                        }
                        break;
                }
            }
        }
        finally
        {
            ShowCursor();
        }
    }

    private async Task<PromptChoice> AskChoiceByLineAsync(string question, IReadOnlyList<PromptChoice> choices, int defaultIndex, CancellationToken cancellationToken)
    {
        Error.WriteLine($"? {question}");
        for (var i = 0; i < choices.Count; i++)
        {
            var text = $"{i + 1}) {choices[i].Label}" + (choices[i].Description is { Length: > 0 } d ? $": {d}" : "");
            foreach (var line in PromptText.Wrap("  " + text, Width))
            {
                Error.WriteLine(line);
            }
        }
        Error.Flush();
        while (true)
        {
            Error.Write($"Choose 1-{choices.Count} or a name, default {choices[defaultIndex].Label}: ");
            Error.Flush();
            var line = await _context.ReadAnswerAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                throw Canceled();
            }
            var answer = line.Trim();
            if (answer.Length == 0)
            {
                return choices[defaultIndex];
            }
            if (int.TryParse(answer, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= choices.Count)
            {
                return choices[number - 1];
            }
            var match = choices.FirstOrDefault(c =>
                string.Equals(c.Value, answer, StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Label, answer, StringComparison.OrdinalIgnoreCase))
                ?? BooleanChoice(choices, answer);
            if (match is not null)
            {
                return match;
            }
            Error.WriteLine($"Please enter a number from 1 to {choices.Count} or one of: {string.Join(", ", choices.Select(c => c.Label))}.");
            Error.Flush();
        }
    }

    private static PromptChoice? BooleanChoice(IReadOnlyList<PromptChoice> choices, string answer) => answer.ToLowerInvariant() switch
    {
        "y" or "yes" => choices.FirstOrDefault(c => c.Value == "true"),
        "n" or "no" => choices.FirstOrDefault(c => c.Value == "false"),
        _ => null,
    };

    private void Update(IReadOnlyList<Line> lines)
    {
        var rendered = new List<string>();
        foreach (var line in lines)
        {
            foreach (var wrapped in PromptText.Wrap(line.Text, Width))
            {
                rendered.Add(PromptText.Style(wrapped, Color ? line.Style : null));
            }
        }
        if (!Ansi)
        {
            foreach (var line in rendered)
            {
                Error.WriteLine(line);
            }
            Error.Flush();
            _blockLines = rendered.Count;
            return;
        }
        if (_blockLines > 0)
        {
            Error.Write($"\x1b[{_blockLines}A");
        }
        Error.Write("\r\x1b[0J");
        foreach (var line in rendered)
        {
            Error.Write(line);
            Error.Write('\n');
        }
        Error.Flush();
        _blockLines = rendered.Count;
    }

    /// <summary>Replaces the prompt block with one line: the question and the answer.</summary>
    private void Collapse(string line)
    {
        var rendered = PromptText.Wrap(line, Width).Select(l => PromptText.Style(l, Color ? "1" : null)).ToList();
        if (!Ansi)
        {
            foreach (var l in rendered)
            {
                Error.WriteLine(l);
            }
            Error.Flush();
            _blockLines = 0;
            return;
        }
        if (_blockLines > 0)
        {
            Error.Write($"\x1b[{_blockLines}A");
        }
        Error.Write("\r\x1b[0J");
        foreach (var l in rendered)
        {
            Error.Write(l);
            Error.Write('\n');
        }
        Error.Flush();
        _blockLines = 0;
    }

    /// <summary>Erases the prompt block, for a cancellation: nothing of the question stays.</summary>
    private void ClearBlock()
    {
        if (_blockLines == 0)
        {
            return;
        }
        if (!Ansi)
        {
            _blockLines = 0;
            return;
        }
        Error.Write($"\x1b[{_blockLines}A");
        Error.Write("\r\x1b[0J");
        Error.Flush();
        _blockLines = 0;
    }

    private void HideCursor()
    {
        if (_cursorHidden || !Ansi)
        {
            return;
        }
        _cursorHidden = true;
        Error.Write("\x1b[?25l");
        Error.Flush();
    }

    private void ShowCursor()
    {
        if (!_cursorHidden)
        {
            return;
        }
        _cursorHidden = false;
        if (Ansi)
        {
            Error.Write("\x1b[?25h");
            Error.Flush();
        }
    }
}

/// <summary>Text helpers for prompts: wrapping to the terminal's width and optional SGR color.</summary>
internal static class PromptText
{
    /// <summary>Splits text into lines no longer than <paramref name="width"/>, breaking at a space where there is one and mid-word otherwise.</summary>
    public static IReadOnlyList<string> Wrap(string text, int width)
    {
        width = Math.Max(1, width);
        var result = new List<string>();
        foreach (var paragraph in text.Split('\n'))
        {
            if (paragraph.Length <= width)
            {
                result.Add(paragraph);
                continue;
            }
            var remaining = paragraph;
            while (remaining.Length > width)
            {
                var breakAt = remaining.LastIndexOf(' ', width);
                if (breakAt <= 0)
                {
                    result.Add(remaining[..width]);
                    remaining = remaining[width..];
                }
                else
                {
                    result.Add(remaining[..breakAt]);
                    remaining = remaining[(breakAt + 1)..];
                }
            }
            result.Add(remaining);
        }
        return result;
    }

    public static string Style(string text, string? sgr) => string.IsNullOrEmpty(sgr) ? text : $"\x1b[{sgr}m{text}\x1b[0m";
}
