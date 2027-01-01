using Aronia.Cli.Output;

namespace Aronia.Cli;

/// <summary>
/// What the CLI reads from and writes to the outside world, so tests can run it in process: the output streams,
/// whether stdout is a terminal, the working directory and the HTTP handler.
/// </summary>
internal sealed class CliContext
{
    public required TextWriter Out { get; init; }

    /// <summary>Standard output as raw bytes, for a command that streams a file to it. Tests replace it.</summary>
    public Func<Stream> OpenOutput { get; init; } = Console.OpenStandardOutput;

    public required TextWriter Error { get; init; }

    /// <summary>
    /// A line for a person on stderr, written so that nothing in it acts on the terminal
    /// (<see cref="Aronia.Cli.Output.TerminalText"/>). Everything that says something of its own goes through here, not <see cref="Error"/>.
    /// </summary>
    public void Say(string line) => Error.WriteLine(Aronia.Cli.Output.TerminalText.Safe(line));

    /// <summary>True when stdout is a terminal (not piped or redirected): readable output instead of JSON.</summary>
    public required bool IsTerminal { get; init; }

    public required string WorkingDirectory { get; init; }

    /// <summary>Standard input: a plan or an operation's input piped in, or a confirmation typed at a prompt.</summary>
    public TextReader In { get; init; } = TextReader.Null;

    /// <summary>
    /// Reads a typed line, giving up when cancelled. A console read can't be interrupted, so it is left waiting on its
    /// thread. <c>aronia dev</c> needs this: nothing else ends it after one Ctrl+C.
    /// </summary>
    public Task<string?> ReadAnswerAsync(CancellationToken cancellationToken) =>
        Task.Run(In.ReadLine, cancellationToken).WaitAsync(cancellationToken);

    /// <summary>True when a person can answer a prompt: stdin and stdout are terminals.</summary>
    public bool IsInteractive { get; init; }

    /// <summary>
    /// Reads one key for an interactive prompt (arrow keys, j/k, digits, Enter, Backspace, Ctrl+C). Null when keys
    /// can't be read, and the prompt falls back to a numbered list and a typed line. Tests replace it.
    /// </summary>
    public Func<CancellationToken, Task<KeyStroke?>>? ReadKey { get; init; } = Output.TerminalConfig.ReadKeyAsync;

    /// <summary>
    /// Puts the terminal in key mode while a prompt reads keys, so Ctrl+C arrives as a key instead of ending the
    /// process before the prompt can restore the cursor. Null when there is no terminal to change. Tests replace it.
    /// </summary>
    public Func<IDisposable?> EnterKeyMode { get; init; } = Output.TerminalConfig.EnterKeyMode;

    /// <summary>The terminal's width in columns for prompts (the console's, 80 when it can't be read). Tests replace it.</summary>
    public Func<int> TerminalWidth { get; init; } = Output.TerminalConfig.DefaultWidth;

    /// <summary>Runs a child process to its end (<c>dotnet new</c>, <c>dotnet tool restore</c>) and returns its exit code and output. Tests replace it.</summary>
    public Func<ProcessCommand, CancellationToken, Task<ProcessResult>> RunProcess { get; init; } = ChildProcess.RunAsync;

    /// <summary>
    /// Runs a long-running child with this process's own streams (<c>dotnet aronia dev</c>), returning its exit code.
    /// Tests replace it.
    /// </summary>
    public Func<ProcessCommand, CancellationToken, Task<int>> RunInheritedProcess { get; init; } = ChildProcess.RunInheritedAsync;

    /// <summary>Reads an environment variable. Tests replace it, so the machine's own variables don't leak in.</summary>
    public Func<string, string?> GetEnvironmentVariable { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>The running executable (the <c>dotnet</c> host for a .NET tool), which <see cref="Invocation"/> reads. Tests replace it.</summary>
    public string? ProcessPath { get; init; } = Environment.ProcessPath;

    /// <summary>Waits between polls of a run. Tests make it immediate.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <summary>
    /// Where the CLI keeps what it remembers for this user: credentials (<c>credentials.json</c>, readable by the user
    /// only), each project's write target. <c>ARONIA_CONFIG_DIR</c>, else <c>$XDG_CONFIG_HOME/aronia</c>, else the
    /// platform's application data folder.
    /// </summary>
    public string ConfigDirectory => GetEnvironmentVariable("ARONIA_CONFIG_DIR") is { Length: > 0 } dir ? dir
        : GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } xdg ? Path.Combine(xdg, "aronia")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "aronia");

    /// <summary>
    /// Whether a coding agent runs the CLI: <c>ARONIA_AGENT=1</c> (or <c>0</c> to say no), else the markers agents set
    /// (<c>CLAUDECODE</c>, <c>CODEX_SANDBOX</c>, <c>CURSOR_AGENT</c>, <c>GEMINI_CLI</c>). Self-reported: it picks the
    /// agent's credentials and turns prompts off, never a boundary (docs/spec/09-security.md#effective-rights).
    /// </summary>
    public bool IsAgent => GetEnvironmentVariable("ARONIA_AGENT") is { Length: > 0 } flag
        ? flag is "1" or "true"
        : new[] { "CLAUDECODE", "CODEX_SANDBOX", "CURSOR_AGENT", "GEMINI_CLI" }.Any(name => GetEnvironmentVariable(name) is { Length: > 0 });

    /// <summary>Opens the platform's keychain (null when there is none). Tests replace it with one in memory.</summary>
    public Func<Func<string, string?>, Host.ISecretVault?> OpenKeychain { get; init; } = Host.SecretVaults.ForPlatform;

    /// <summary>
    /// Whether token secrets go to the OS keychain (docs/spec/08-agents.md#install-and-connect): <c>ARONIA_KEYCHAIN=1</c>
    /// or <c>0</c> says so; otherwise yes when the config folder is the default one. A folder named with
    /// <c>ARONIA_CONFIG_DIR</c> (tests, scripts, CI) keeps everything in it, so nothing reaches the user's keychain.
    /// </summary>
    public bool UseKeychain => GetEnvironmentVariable("ARONIA_KEYCHAIN") is { Length: > 0 } flag
        ? flag is "1" or "true"
        : GetEnvironmentVariable("ARONIA_CONFIG_DIR") is not { Length: > 0 };

    /// <summary>The keychain new secrets go to: the platform's when <see cref="UseKeychain"/>, else null (the file).</summary>
    public Host.ISecretVault? Keychain => UseKeychain ? OpenKeychain(GetEnvironmentVariable) : null;

    /// <summary>Opens a URL in the person's browser (the browser sign-in); false when it can't. Tests replace it with a scripted browser.</summary>
    public Func<string, bool> OpenBrowser { get; init; } = Host.BrowserSignIn.OpenInBrowser;

    /// <summary>Creates the HTTP handler for calls to a host. Tests replace it.</summary>
    public Func<HttpMessageHandler> CreateHttpHandler { get; init; } = () => new SocketsHttpHandler();

    /// <summary>How long a call to a host may take.</summary>
    public TimeSpan HttpTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a stdio MCP confirmation question may wait; terminal prompts have no deadline.</summary>
    public TimeSpan ConfirmationTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long a file's download may go without a byte. It has no limit in all: a large file takes the time it takes.</summary>
    public TimeSpan DownloadIdleTimeout { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Delay before a watched file is read after it changed, so a writer can finish.</summary>
    public TimeSpan WatchDebounce { get; init; } = TimeSpan.FromMilliseconds(150);

    /// <summary>
    /// How long <c>aronia dev</c> lets <c>/health/ready</c> succeed without the server being the host this run started
    /// before it refuses with <c>hostNotOurs</c>. Tests shorten it.
    /// </summary>
    public TimeSpan DevHostNotOursWait { get; init; } = TimeSpan.FromSeconds(10);

    public static CliContext FromConsole()
    {
        var inputRedirected = Console.IsInputRedirected;
        var outputRedirected = Console.IsOutputRedirected;
        var errorRedirected = Console.IsErrorRedirected;
        var streams = ConsoleStreams.Open(
            inputRedirected,
            outputRedirected,
            errorRedirected,
            () => Console.In,
            () => Console.Out,
            () => Console.Error,
            Console.OpenStandardInput,
            Console.OpenStandardOutput,
            Console.OpenStandardError);
        return new()
        {
            Out = streams.Out,
            Error = streams.Error,
            IsTerminal = !outputRedirected,
            IsInteractive = !outputRedirected && !inputRedirected,
            In = streams.In,
            WorkingDirectory = Directory.GetCurrentDirectory(),
        };
    }

    /// <summary>Creates the config folder (or a folder in it) readable by the user only (mode 0700 on Unix), and returns its path.</summary>
    public string EnsureConfigDirectory(string? sub = null)
    {
        var root = ConfigDirectory;
        Create(root);
        if (sub is null)
        {
            return root;
        }
        var path = Path.Combine(root, sub);
        Create(path);
        return path;

        static void Create(string path)
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(path);
                return;
            }
            var existed = Directory.Exists(path);
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (!existed)
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    public string ResolvePath(string path) => Path.GetFullPath(Path.Combine(WorkingDirectory, path));

    /// <summary>A path for messages: relative to the working directory when it is inside it.</summary>
    public string Display(string fullPath)
    {
        var relative = Path.GetRelativePath(WorkingDirectory, fullPath);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? fullPath : relative.Replace('\\', '/');
    }
}
