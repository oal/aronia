using System.Globalization;
using System.Runtime.InteropServices;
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
internal static partial class TerminalConfig
{
    private const int StdOutputHandle = -11;
    private const uint EnableVirtualTerminalProcessing = 0x0004;

    [LibraryImport("kernel32.dll", EntryPoint = "GetStdHandle", SetLastError = true)]
    private static partial IntPtr GetStdHandle(int nStdHandle);

    [LibraryImport("kernel32.dll", EntryPoint = "GetConsoleMode", SetLastError = true)]
    private static partial int GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [LibraryImport("kernel32.dll", EntryPoint = "SetConsoleMode", SetLastError = true)]
    private static partial int SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    private static readonly ConsoleKeyReader ConsoleKeys = new(() => Console.ReadKey(intercept: true));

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
        return await ConsoleKeys.ReadAsync(cancellationToken).ConfigureAwait(false);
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
    /// Puts the terminal in key mode while a prompt reads keys: Ctrl+C arrives as a key instead of ending the
    /// process before the prompt can restore the cursor, and on Windows ANSI escape processing is turned on.
    /// Null when the terminal can't be put in key mode, so the prompt falls back to a numbered list and a typed line.
    /// </summary>
    public static IDisposable? EnterKeyMode()
    {
        if (Console.IsInputRedirected)
        {
            return null;
        }
        var outputMode = ConsoleOutputMode.TryEnableAnsi();
        if (outputMode is null)
        {
            return null;
        }
        try
        {
            var previous = Console.TreatControlCAsInput;
            Console.TreatControlCAsInput = true;
            return new KeyMode(previous, outputMode);
        }
        catch (Exception e) when (e is IOException or PlatformNotSupportedException)
        {
            outputMode.Dispose();
            return null;
        }
    }

    /// <summary>
    /// The key mode a prompt uses, or null when it must fall back to plain lines: a dumb terminal, or a terminal
    /// that couldn't enter key mode (on Windows, one that wouldn't turn on ANSI escape processing).
    /// </summary>
    internal static IDisposable? BeginKeys(bool isDumb, Func<IDisposable?> enterKeyMode) =>
        isDumb ? null : enterKeyMode();

    private sealed class KeyMode(bool treatControlCAsInput, IDisposable outputMode) : IDisposable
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
            outputMode.Dispose();
        }
    }

    /// <summary>The console output mode changed for ANSI escape processing, put back on dispose.</summary>
    private sealed class ConsoleOutputMode(IntPtr handle, uint previousMode, bool changed) : IDisposable
    {
        /// <summary>
        /// Turns on ENABLE_VIRTUAL_TERMINAL_PROCESSING on Windows, where cursor movement and redrawing need it.
        /// Null when it can't be turned on, so the prompt falls back to a numbered list.
        /// </summary>
        public static ConsoleOutputMode? TryEnableAnsi()
        {
            if (!OperatingSystem.IsWindows())
            {
                return new ConsoleOutputMode(IntPtr.Zero, 0, false);
            }
            var handle = GetStdHandle(StdOutputHandle);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            {
                return null;
            }
            if (GetConsoleMode(handle, out var mode) == 0)
            {
                return null;
            }
            if ((mode & EnableVirtualTerminalProcessing) != 0)
            {
                return new ConsoleOutputMode(handle, mode, false);
            }
            if (SetConsoleMode(handle, mode | EnableVirtualTerminalProcessing) == 0)
            {
                return null;
            }
            return new ConsoleOutputMode(handle, mode, true);
        }

        public void Dispose()
        {
            if (changed)
            {
                _ = SetConsoleMode(handle, previousMode);
            }
        }
    }
}

/// <summary>
/// Reads keys from the console one at a time. <see cref="Console.ReadKey(bool)"/> can't be canceled, so a canceled
/// read stays pending and the next read takes its key instead of starting a second read that would swallow input
/// meant for later work in the process.
/// </summary>
internal sealed class ConsoleKeyReader(Func<ConsoleKeyInfo> readKey)
{
    private readonly object _gate = new();
    private Task<KeyStroke?>? _pending;

    public async Task<KeyStroke?> ReadAsync(CancellationToken cancellationToken)
    {
        Task<KeyStroke?> pending;
        lock (_gate)
        {
            pending = _pending ??= Task.Run(ReadOne);
        }
        KeyStroke? key;
        try
        {
            key = await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The read stays pending: its key is for the next read, not swallowed.
            throw;
        }
        catch
        {
            lock (_gate)
            {
                if (ReferenceEquals(_pending, pending))
                {
                    _pending = null;
                }
            }
            throw;
        }
        lock (_gate)
        {
            if (ReferenceEquals(_pending, pending))
            {
                _pending = null;
            }
        }
        return key;
    }

    private KeyStroke? ReadOne()
    {
        try
        {
            return TerminalConfig.Convert(readKey());
        }
        catch (Exception e) when (e is InvalidOperationException or IOException)
        {
            return null;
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
    private List<string> _blockLines = [];
    private bool _cursorHidden;

    private TextWriter Error => _context.Error;

    public static CliProblemException Canceled() => new(new CliProblem("cancelled", "cancelled", "Canceled."));

    private bool IsDumb => string.Equals(_context.GetEnvironmentVariable("TERM"), "dumb", StringComparison.OrdinalIgnoreCase);

    /// <summary>Color is used only when NO_COLOR is unset; the markers say the same without it.</summary>
    private bool Color => string.IsNullOrEmpty(_context.GetEnvironmentVariable("NO_COLOR"));

    private IDisposable? BeginKeys() =>
        _context.ReadKey is null ? null : TerminalConfig.BeginKeys(IsDumb, _context.EnterKeyMode);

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
        var keyMode = BeginKeys();
        if (keyMode is null)
        {
            return await AskTextByLineAsync(question, initial, validate, cancellationToken, initialError, suggest).ConfigureAwait(false);
        }
        using (keyMode)
        {
            HideCursor();
            try
            {
                var text = new StringBuilder(initial);
                string? error = initialError;
                while (true)
                {
                    var lines = new List<Line> { new($"? {TerminalText.Safe(question)} {TerminalText.Safe(text.ToString())}█", "1;36") };
                    if (error is not null)
                    {
                        lines.Add(new Line("  " + TerminalText.Safe(error), "31"));
                    }
                    Draw(lines);
                    var key = await _context.ReadKey!(cancellationToken).ConfigureAwait(false);
                    if (key is null)
                    {
                        ClearBlock();
                        ShowCursor();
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
                                var pair = text.Length >= 2 && char.IsLowSurrogate(text[^1]) && char.IsHighSurrogate(text[^2]);
                                text.Length -= pair ? 2 : 1;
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
                            Collapse($"? {TerminalText.Safe(question)} {TerminalText.Safe(value)}");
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
    }

    private async Task<string> AskTextByLineAsync(string question, string initial, Func<string, string?>? validate, CancellationToken cancellationToken,
        string? initialError, Func<string, string?>? suggest)
    {
        if (initialError is not null)
        {
            Error.WriteLine("  " + TerminalText.Safe(initialError));
            Error.Flush();
        }
        while (true)
        {
            Error.Write($"? {TerminalText.Safe(question)}{(initial.Length > 0 ? $" [{TerminalText.Safe(initial)}]" : "")}: ");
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
                Error.WriteLine($"  {TerminalText.Safe(problem)}");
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
        var keyMode = BeginKeys();
        if (keyMode is null)
        {
            return await AskChoiceByLineAsync(question, choices, defaultIndex, cancellationToken).ConfigureAwait(false);
        }
        using (keyMode)
        {
            HideCursor();
            try
            {
                var selected = defaultIndex;
                while (true)
                {
                    var lines = new List<Line> { new($"? {TerminalText.Safe(question)}", "1;36") };
                    for (var i = 0; i < choices.Count; i++)
                    {
                        var marker = i == selected ? "> " : "  ";
                        lines.Add(new Line($"{marker}{i + 1}) {TerminalText.Safe(choices[i].Label)}", i == selected ? "1;36" : null));
                    }
                    if (choices[selected].Description is { Length: > 0 } description)
                    {
                        lines.Add(new Line("    " + TerminalText.Safe(description), "2"));
                    }
                    lines.Add(new Line($"  Arrow keys or j/k move, 1-{choices.Count} picks, Enter chooses, Ctrl+C cancels.", "2"));
                    Draw(lines);

                    var key = await _context.ReadKey!(cancellationToken).ConfigureAwait(false);
                    if (key is null)
                    {
                        ClearBlock();
                        ShowCursor();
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
                            Collapse($"? {TerminalText.Safe(question)} {TerminalText.Safe(choices[selected].Label)}");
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
    }

    private async Task<PromptChoice> AskChoiceByLineAsync(string question, IReadOnlyList<PromptChoice> choices, int defaultIndex, CancellationToken cancellationToken)
    {
        Error.WriteLine($"? {TerminalText.Safe(question)}");
        for (var i = 0; i < choices.Count; i++)
        {
            Error.WriteLine($"  {i + 1}) {TerminalText.Safe(choices[i].Label)}");
            if (choices[i].Description is { Length: > 0 } description)
            {
                foreach (var line in PromptText.Wrap("    " + TerminalText.Safe(description), WrapWidth(Width)))
                {
                    Error.WriteLine(line);
                }
            }
        }
        Error.Flush();
        while (true)
        {
            Error.Write($"Choose 1-{choices.Count} or a name, default {TerminalText.Safe(choices[defaultIndex].Label)}: ");
            Error.Flush();
            string? line;
            try
            {
                line = await _context.ReadAnswerAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // A signal in the line fallback: for the prompt this is the same as Ctrl+C.
                throw Canceled();
            }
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
            Error.WriteLine($"Please enter a number from 1 to {choices.Count} or one of: {string.Join(", ", choices.Select(c => TerminalText.Safe(c.Label)))}.");
            Error.Flush();
        }
    }

    private static PromptChoice? BooleanChoice(IReadOnlyList<PromptChoice> choices, string answer) => answer.ToLowerInvariant() switch
    {
        "y" or "yes" => choices.FirstOrDefault(c => c.Value == "true"),
        "n" or "no" => choices.FirstOrDefault(c => c.Value == "false"),
        _ => null,
    };

    /// <summary>
    /// Replaces the prompt block drawn last time. The block is stored as the lines it wrote at the old width, so
    /// after a resize it moves up by the rows those lines take at the new width before erasing.
    /// </summary>
    private void Draw(IReadOnlyList<Line> lines, bool keep = true)
    {
        var width = Width;
        if (_blockLines.Count > 0)
        {
            Error.Write($"\x1b[{RowsToMoveUp(width)}A");
        }
        Error.Write("\r\x1b[0J");
        var drawn = new List<string>();
        // One column less than the width: on Windows a row that exactly fills the window moves to the next row
        // before the newline, and the newline then adds a row the move-up doesn't count.
        var wrapWidth = WrapWidth(width);
        foreach (var line in lines)
        {
            foreach (var wrapped in PromptText.Wrap(line.Text, wrapWidth))
            {
                drawn.Add(wrapped);
                Error.Write(PromptText.Style(wrapped, Color ? line.Style : null));
                Error.Write('\n');
            }
        }
        Error.Flush();
        _blockLines = keep ? drawn : [];
    }

    private static int WrapWidth(int width) => Math.Max(1, width - 1);

    /// <summary>The rows the block takes now: a resized terminal wraps the drawn lines again, at its full width.</summary>
    private int RowsToMoveUp(int width) => _blockLines.Sum(line => Math.Max(1, (line.Length + width - 1) / width));

    /// <summary>Replaces the prompt block with one line: the question and the answer.</summary>
    private void Collapse(string line) => Draw([new Line(line, "1")], keep: false);

    /// <summary>Erases the prompt block, for a cancellation: nothing of the question stays.</summary>
    private void ClearBlock()
    {
        if (_blockLines.Count == 0)
        {
            return;
        }
        Error.Write($"\x1b[{RowsToMoveUp(Width)}A");
        Error.Write("\r\x1b[0J");
        Error.Flush();
        _blockLines = [];
    }

    private void HideCursor()
    {
        if (_cursorHidden)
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
        Error.Write("\x1b[?25h");
        Error.Flush();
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
