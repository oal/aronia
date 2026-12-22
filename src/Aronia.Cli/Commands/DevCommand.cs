using System.CommandLine;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Aronia.Cli.Codegen;
using Aronia.Cli.Config;
using Aronia.Cli.Host;
using Aronia.Cli.Manifest;
using Aronia.Cli.Output;
using Aronia.Cli.Plans;

namespace Aronia.Cli.Commands;

/// <summary>
/// <c>aronia dev</c>: the local dev loop without Aspire (docs/spec/11-dx-testing.md#the-local-dev-loop). Postgres 18 in a
/// container with a persistent volume (none for a project with SQLite storage, <c>dev.storage</c> in aronia.json), the host under <c>dotnet watch</c> with a development token, the seed applied once
/// the host is ready, <c>codegen --watch</c>, and the front-end dev server with <c>ARONIA_URL</c> and the revalidate
/// webhook wired from the host to it. Ctrl+C stops them all and the container (the volume stays).
/// </summary>
internal static class DevCommand
{
    public static Command Create(CliContext context, Func<CliOutput> output, Func<Command> root)
    {
        var noWeb = new Option<bool>("--no-web") { Description = "Don't start the front end." };
        var noSeed = new Option<bool>("--no-seed") { Description = "Don't apply the seed plan once the host is ready." };
        var reset = new Option<bool>("--reset")
        {
            Description = "Start from an empty database (losing local users, passkeys and tokens; uploaded files stay), then seed as usual unless --no-seed. On a terminal it asks first; in a pipe or for an agent the flag is the confirmation.",
        };
        var pgPort = new Option<int?>("--pg-port") { Description = "The port Postgres listens on, on 127.0.0.1 (default: dev.pgPort in aronia.json, else 55432). Unused with SQLite storage.", HelpName = "port" };
        var command = new Command("dev",
            "Run the project locally without Aspire: Postgres in a container (persistent volume; none for a project with SQLite storage), the host under dotnet watch, the seed, codegen --watch and the front-end dev server. Ctrl+C stops everything.")
        {
            noWeb, noSeed, reset, pgPort,
        };
        command.SetAction((parse, cancellationToken) => CliRunner.RunAsync(output(), () =>
            RunAsync(context, output(), root, parse.GetValue(noWeb), parse.GetValue(noSeed), parse.GetValue(reset), parse.GetValue(pgPort), cancellationToken), cancellationToken));
        return command;
    }

    private static async Task<int> RunAsync(CliContext context, CliOutput output, Func<Command> root, bool noWeb, bool noSeed, bool reset, int? pgPortOption, CancellationToken cancellationToken)
    {
        // aronia dev is a log for a person whoever runs it (an agent included): its notes and the processes' output go
        // to stderr as text, and only its final result goes to stdout in the output contract.
        var log = CliOutput.Log(context);
        var config = ProjectConfig.Find(context) ?? throw new CliProblemException(new CliProblem("usage", "noConfig", "There is no aronia.json here or above.",
            Hint: $"Run {Invocation.Prefix} dev in a project made with dotnet new aronia."));
        var host = config.DevHost is { } h && Directory.Exists(h) ? h : throw new CliProblemException(new CliProblem("usage", "badConfig",
            "aronia.json names no host project for aronia dev.", Hint: "Add \"dev\": { \"host\": \"Example.Cms\", \"web\": \"web\" } to aronia.json."));
        var url = config.Environments.TryGetValue("local", out var local) ? local : throw new CliProblemException(new CliProblem("usage", "badConfig",
            "aronia.json has no local environment, so aronia dev doesn't know the host's URL.", Hint: "Add \"environments\": { \"local\": { \"url\": \"http://localhost:5180\" } }."));
        var web = !noWeb && config.DevWeb is { } w && Directory.Exists(w) ? w : null;
        // SQLite storage is a file the host opens itself: no container, and no runtime to need.
        var runtime = config.Sqlite ? null : ContainerRuntime(context);
        var pgPort = ResolvePgPort(pgPortOption, config);
        var name = "aronia-dev-" + new string([.. Path.GetFileName(config.Directory).ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
        var baseUrl = url.ToString().TrimEnd('/');
        var token = "aru_dev_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var secret = "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var webUrl = $"http://localhost:{config.DevWebPort}";

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var allChildren = new List<Process>();
        var activeChildren = new List<Process>();
        var hostGate = new object();
        Process? hostProcess = null;
        HostBuild? hostBuild = null;
        var changeGate = new SemaphoreSlim(1, 1);
        using var manifestSignal = new SemaphoreSlim(0);
        FileSystemWatcher? manifestWatcher = null;
        Task? watcherTask = null;
        (string Id, string? Locale)? only = null;
        try
        {
            if (runtime is null)
            {
                log.Note("Database: the host's SQLite file (no container)");
                if (reset)
                {
                    var file = SqliteDatabasePath(context, config);
                    await ConfirmResetAsync(context, log, stop.Token).ConfigureAwait(false);
                    ResetSqliteFile(log, file);
                }
            }
            else
            {
                log.Note($"Postgres: container {name} (volume {name}-pgdata) on 127.0.0.1:{pgPort}");
                if (reset)
                {
                    // Ask before touching the container: declining must change nothing, not even start or recreate it.
                    await ConfirmResetAsync(context, log, stop.Token).ConfigureAwait(false);
                }
                await EnsurePostgresAsync(context, runtime, name, pgPort, stop.Token).ConfigureAwait(false);
                if (reset)
                {
                    await ResetPostgresAsync(context, runtime, name, pgPort, stop.Token).ConfigureAwait(false);
                    log.Note("Database: reset to an empty database.");
                }
            }

            var initialState = ReadOnlySite(context, config, out var initial);
            only = initialState == OnlySiteState.SingleSite ? initial : null;
            var manifestUnreadable = initialState == OnlySiteState.Unreadable;
            Dictionary<string, string> HostEnvironmentFor((string Id, string? Locale)? site) =>
                HostEnvironment(runtime is null ? null : pgPort, token, baseUrl, web is null ? null : webUrl, secret, site?.Id, site?.Locale);

            void StartHost()
            {
                foreach (var file in HostBuild.RemoveUnfinishedAppHosts(host))
                {
                    log.Note($"Host: removed {context.Display(file)}, which an interrupted build left unfinished.");
                }
                var build = new HostBuild();
                var process = Start(context, "host", "dotnet", ["watch", "run", "--project", host, "--no-launch-profile", "--non-interactive", "--", "--urls", baseUrl], host, HostEnvironmentFor(only), build.Read);
                lock (hostGate)
                {
                    hostProcess = process;
                    hostBuild = build;
                    activeChildren.Add(process);
                    allChildren.Add(process);
                }
            }

            void StopHost()
            {
                Process? process;
                lock (hostGate)
                {
                    process = hostProcess;
                    hostProcess = null;
                    if (process is not null)
                    {
                        activeChildren.Remove(process);
                    }
                }
                if (process is not null)
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill(entireProcessTree: true);
                            process.WaitForExit(10_000);
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        // It exited meanwhile.
                    }
                }
            }

            // The model's build writes the manifest while the host's is still going on, and stopping that one can leave files
            // the next build wrongly takes as up to date (HostBuild).
            async Task WaitForHostBuildAsync(CancellationToken ct)
            {
                Process? process;
                HostBuild? build;
                lock (hostGate)
                {
                    (process, build) = (hostProcess, hostBuild);
                }
                if (process is null || build is null || HasExited(process))
                {
                    return;
                }
                // The limit is for a dotnet watch that doesn't say when a build ends.
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromMinutes(5));
                await Task.WhenAny(build.EndAsync(), process.WaitForExitAsync(limit.Token)).ConfigureAwait(false);
                await limit.CancelAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }

            async Task<ManifestApply> ApplyManifestChangeAsync(CancellationToken ct)
            {
                await changeGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // A manifest the build is halfway through writing is not a model with no single site: keep what the host
                    // was given, and try again after the watch's debounce.
                    var state = ReadOnlySite(context, config, out var next);
                    if (state == OnlySiteState.Unreadable)
                    {
                        manifestUnreadable = true;
                        return ManifestApply.Retry;
                    }
                    manifestUnreadable = false;
                    if (Equals(next, only))
                    {
                        return ManifestApply.Unchanged;
                    }
                    await WaitForHostBuildAsync(ct).ConfigureAwait(false);
                    // The build may have written the manifest again meanwhile.
                    state = ReadOnlySite(context, config, out next);
                    if (state == OnlySiteState.Unreadable)
                    {
                        manifestUnreadable = true;
                        return ManifestApply.Retry;
                    }
                    if (Equals(next, only))
                    {
                        return ManifestApply.Unchanged;
                    }
                    var previous = only;
                    only = next;
                    var reason = previous is null
                        ? $"the model now has one site ('{next!.Value.Id}')"
                        : next is null
                            ? $"the model no longer has one site (it was '{previous.Value.Id}')"
                            : $"the model's site changed from '{previous.Value.Id}' to '{next.Value.Id}'";
                    log.Note($"Host: {reason}; restarting it with the new site settings.");
                    StopHost();
                    StartHost();
                    return ManifestApply.Changed;
                }
                finally
                {
                    changeGate.Release();
                }
            }

            async Task DebounceManifestAsync(CancellationToken ct)
            {
                await Task.Delay(context.WatchDebounce, ct).ConfigureAwait(false);
                while (manifestSignal.Wait(0))
                {
                }
            }

            async Task<ManifestApply> SettleManifestAsync(CancellationToken ct)
            {
                await DebounceManifestAsync(ct).ConfigureAwait(false);
                var result = await ApplyManifestChangeAsync(ct).ConfigureAwait(false);
                for (var attempt = 0; result == ManifestApply.Retry && attempt < 2; attempt++)
                {
                    await Task.Delay(context.WatchDebounce, ct).ConfigureAwait(false);
                    while (manifestSignal.Wait(0))
                    {
                    }
                    result = await ApplyManifestChangeAsync(ct).ConfigureAwait(false);
                }
                return result == ManifestApply.Retry ? ManifestApply.Unchanged : result;
            }

            async Task WaitForHostReadyAsync(CancellationToken ct)
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(10);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (DateTime.UtcNow > deadline)
                    {
                        throw new CliProblemException(new CliProblem("unavailable", "timeout", $"The host didn't become ready at {baseUrl}/health/ready."));
                    }
                    if ((manifestSignal.CurrentCount > 0 || manifestUnreadable) && await SettleManifestAsync(ct).ConfigureAwait(false) == ManifestApply.Changed)
                    {
                        continue;
                    }
                    Process? current;
                    lock (hostGate)
                    {
                        current = hostProcess;
                    }
                    if (current is null || HasExited(current))
                    {
                        // The host may have exited because the model changed under its old site address: check once.
                        if (await SettleManifestAsync(ct).ConfigureAwait(false) == ManifestApply.Changed)
                        {
                            continue;
                        }
                        var failed = false;
                        var exitCode = 0;
                        lock (hostGate)
                        {
                            // Another restart may have replaced the host while this was checking it: only the current host's
                            // exit is a failure.
                            if (current is not null && ReferenceEquals(hostProcess, current) && HasExited(current))
                            {
                                failed = true;
                                exitCode = current.ExitCode;
                            }
                        }
                        if (failed)
                        {
                            throw new CliProblemException(new CliProblem("internal", "processFailed", $"The host exited (exit code {exitCode}) before it was ready.", Hint: "Its output is above."));
                        }
                        await Task.Delay(1000, ct).ConfigureAwait(false);
                        continue;
                    }
                    try
                    {
                        using var response = await http.GetAsync(new Uri(baseUrl + "/health/ready"), ct).ConfigureAwait(false);
                        if (response.IsSuccessStatusCode)
                        {
                            log.Note("Host: ready");
                            return;
                        }
                    }
                    catch (HttpRequestException)
                    {
                        // Not listening yet (it builds first).
                    }
                    catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // Timed out; try again.
                    }
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                }
            }

            var manifestPath = config.ManifestPath;
            if (manifestPath is not null && Path.GetDirectoryName(manifestPath) is { } manifestDirectory && Directory.Exists(manifestDirectory))
            {
                manifestWatcher = new FileSystemWatcher(manifestDirectory, Path.GetFileName(manifestPath))
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
                };
                void Signal(object? sender, FileSystemEventArgs e)
                {
                    try
                    {
                        manifestSignal.Release();
                    }
                    catch (SemaphoreFullException)
                    {
                    }
                }
                manifestWatcher.Changed += Signal;
                manifestWatcher.Created += Signal;
                manifestWatcher.Renamed += Signal;
                manifestWatcher.EnableRaisingEvents = true;
            }

            log.Note($"Host: dotnet watch in {context.Display(host)} at {baseUrl}");
            StartHost();
            await WaitForHostReadyAsync(stop.Token).ConfigureAwait(false);

            if (!noSeed && File.Exists(config.SeedPlan))
            {
                await SeedAsync(context, log, baseUrl, token, config.SeedPlan, stop.Token).ConfigureAwait(false);
            }

            // Codegen runs only for a project with a front end to generate for (codegen.output in aronia.json).
            var codegen = config.ManifestPath is not null && config.CodegenOutput is not null
                ? CodegenCommand.RunAsync(context, log, new CodegenCommand.CodegenOptions(null, null, null, Watch: true, Check: false), stop.Token)
                : null;

            if (web is not null)
            {
                var npm = OperatingSystem.IsWindows() ? "npm.cmd" : "npm";
                if (!Directory.Exists(Path.Combine(web, "node_modules")))
                {
                    log.Note("Front end: npm install");
                    using var install = Start(context, "web", npm, ["install", "--no-audit", "--no-fund"], web, new Dictionary<string, string>());
                    await install.WaitForExitAsync(stop.Token).ConfigureAwait(false);
                    if (install.ExitCode != 0)
                    {
                        throw new CliProblemException(new CliProblem("internal", "processFailed", $"npm install failed in {context.Display(web)} (exit code {install.ExitCode})."));
                    }
                }
                log.Note($"Front end: npm run dev at {webUrl}");
                var webProcess = Start(context, "web", npm, ["run", "dev"], web, WebEnvironment(config.DevWebPort, baseUrl, secret));
                lock (hostGate)
                {
                    activeChildren.Add(webProcess);
                    allChildren.Add(webProcess);
                }
            }
            var skill = KeepSkillAsync(context, log, baseUrl, token, Path.Combine(config.Directory, ".claude", "skills", "aronia"), root, stop.Token);
            if (manifestWatcher is not null)
            {
                watcherTask = Task.Run(async () =>
                {
                    while (!stop.Token.IsCancellationRequested)
                    {
                        if (manifestUnreadable)
                        {
                            // A manifest left unreadable (a half-written file, or one written before the watcher began) is
                            // retried after a short delay even without another file event.
                            await manifestSignal.WaitAsync(TimeSpan.FromMilliseconds(500), stop.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            await manifestSignal.WaitAsync(stop.Token).ConfigureAwait(false);
                        }
                        if (await SettleManifestAsync(stop.Token).ConfigureAwait(false) == ManifestApply.Changed)
                        {
                            await WaitForHostReadyAsync(stop.Token).ConfigureAwait(false);
                        }
                    }
                }, stop.Token);
            }
            log.Note("Running. Press Ctrl+C to stop.");

            // Until Ctrl+C, or until a child exits on its own (a crash), which stops the rest.
            while (!stop.Token.IsCancellationRequested)
            {
                List<Process> snapshot;
                lock (hostGate)
                {
                    snapshot = [.. activeChildren];
                }
                var exits = snapshot.Select(c => c.WaitForExitAsync(stop.Token)).ToList();
                if (codegen is not null)
                {
                    exits.Add(codegen);
                }
                exits.Add(skill);
                if (watcherTask is not null)
                {
                    exits.Add(watcherTask);
                }
                exits.Add(Task.Delay(Timeout.Infinite, stop.Token));
                await Task.WhenAny([.. exits]).ConfigureAwait(false);
                if (stop.Token.IsCancellationRequested)
                {
                    break;
                }
                if (watcherTask is not null && (watcherTask.IsFaulted || watcherTask.IsCanceled))
                {
                    await watcherTask.ConfigureAwait(false);
                }
                if (watcherTask is not null && watcherTask.IsCompleted)
                {
                    await watcherTask.ConfigureAwait(false);
                }
                Process? currentHost;
                lock (hostGate)
                {
                    currentHost = hostProcess;
                }
                Process? crashed;
                lock (hostGate)
                {
                    crashed = activeChildren.FirstOrDefault(c =>
                    {
                        try
                        {
                            return c.HasExited;
                        }
                        catch (InvalidOperationException)
                        {
                            return false;
                        }
                    });
                }
                if (crashed is not null)
                {
                    if (crashed == currentHost && await ApplyManifestChangeAsync(stop.Token).ConfigureAwait(false) == ManifestApply.Changed)
                    {
                        await WaitForHostReadyAsync(stop.Token).ConfigureAwait(false);
                        continue;
                    }
                    lock (hostGate)
                    {
                        if (hostProcess != crashed && !activeChildren.Contains(crashed))
                        {
                            // The watcher restarted the host as the model changed.
                            continue;
                        }
                    }
                    throw new CliProblemException(new CliProblem("internal", "processFailed", $"A process aronia dev started exited (exit code {crashed.ExitCode}).",
                        Hint: "Its output is above."));
                }
                if (codegen is not null && codegen.IsCompleted)
                {
                    await codegen.ConfigureAwait(false);
                    throw new CliProblemException(new CliProblem("internal", "processFailed", "codegen --watch exited before aronia dev stopped.", Hint: "Its output is above."));
                }
                if (skill.IsCompleted)
                {
                    await skill.ConfigureAwait(false);
                    throw new CliProblemException(new CliProblem("internal", "processFailed", "The skill watcher exited before aronia dev stopped.", Hint: "Its output is above."));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Ctrl+C.
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            manifestWatcher?.Dispose();
            if (watcherTask is not null)
            {
                try
                {
                    await watcherTask.ConfigureAwait(false);
                }
                catch (Exception e) when (e is OperationCanceledException or CliProblemException)
                {
                    // Stopped.
                }
            }
            foreach (var child in allChildren)
            {
                try
                {
                    if (!child.HasExited)
                    {
                        child.Kill(entireProcessTree: true);
                    }
                }
                catch (InvalidOperationException)
                {
                    // It exited meanwhile.
                }
            }
            foreach (var child in allChildren)
            {
                child.Dispose();
            }
            if (runtime is not null)
            {
                await RunToEndAsync(runtime, ["stop", name], CancellationToken.None).ConfigureAwait(false);
            }
            log.Note(runtime is null ? "Stopped (the data stays in the host's SQLite file)." : $"Stopped (the data stays in the volume {name}-pgdata).");
        }
        output.Result(runtime is null ? new JsonObject { ["stopped"] = true } : new JsonObject { ["stopped"] = true, ["container"] = name, ["volume"] = $"{name}-pgdata" }, "stopped");
        return 0;
    }

    /// <summary>Podman or Docker, for Postgres.</summary>
    internal static string ContainerRuntime(CliContext context)
    {
        if (context.GetEnvironmentVariable("ARONIA_CONTAINER_CLI") is { Length: > 0 } configured)
        {
            return (File.Exists(configured) ? configured : FindOnPath(configured))
                ?? throw new CliProblemException(new CliProblem("usage", "noContainerRuntime", $"ARONIA_CONTAINER_CLI names {configured}, which isn't a file or on the PATH.",
                    Hint: "Set ARONIA_CONTAINER_CLI to podman or docker (or a path to one), or unset it."));
        }
        return FindOnPath("podman") ?? FindOnPath("docker")
            ?? throw new CliProblemException(new CliProblem("usage", "noContainerRuntime", "aronia dev runs Postgres in a container, and neither podman nor docker is on the PATH.",
                Hint: "Install Podman or Docker, or use aspire run."));
    }

    /// <summary>What reading the manifest says about the model's single site.</summary>
    internal enum OnlySiteState
    {
        /// <summary>The manifest declares exactly one site.</summary>
        SingleSite,

        /// <summary>The manifest declares no sites, or more than one.</summary>
        NoSingleSite,

        /// <summary>The manifest is missing, invalid, or mid-write; keep the previous site settings and try again.</summary>
        Unreadable,
    }

    /// <summary>What comparing the manifest with the host's site settings led to.</summary>
    private enum ManifestApply
    {
        Unchanged,
        Changed,
        Retry,
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the model's site when the committed manifest declares exactly one: the one the front end serves, so its
    /// origin is the front end's URL; with a host per locale, its default locale's origin (the other locales have none in
    /// development, so they are read by path with their locale). <see cref="OnlySiteState.NoSingleSite"/> means the manifest
    /// has zero or several sites (which site a front end serves isn't known then); <see cref="OnlySiteState.Unreadable"/>
    /// means it is missing, invalid or being written (keep the host's previous site settings and look again).
    /// </summary>
    internal static OnlySiteState ReadOnlySite(CliContext context, ProjectConfig config, out (string Id, string? Locale)? site)
    {
        site = null;
        if (config.ManifestPath is not { } path || !File.Exists(path))
        {
            return OnlySiteState.Unreadable;
        }
        try
        {
            if (ManifestLoader.FromFile(path, context).Manifest.Sites is not [{ } only])
            {
                return OnlySiteState.NoSingleSite;
            }
            site = (only.Id, only.UrlStrategy == "hostPerLocale" ? only.DefaultLocale ?? only.Locales.FirstOrDefault() : null);
            return OnlySiteState.SingleSite;
        }
        catch (Exception e) when (e is CliProblemException or IOException or UnauthorizedAccessException)
        {
            return OnlySiteState.Unreadable;
        }
    }

    /// <summary>The Postgres port <c>aronia dev</c> uses: <c>--pg-port</c>, else <c>dev.pgPort</c> in aronia.json, else 55432.</summary>
    internal static int ResolvePgPort(int? option, ProjectConfig config) => option ?? config.DevPgPort ?? 55432;

    /// <summary>Prints what a reset loses and asks on a terminal; in a pipe or for an agent the flag is the confirmation.</summary>
    internal static async Task ConfirmResetAsync(CliContext context, CliOutput log, CancellationToken cancellationToken)
    {
        log.Note("Reset: starting from an empty database loses local users, passkeys and tokens; uploaded files stay (blobs.collect removes them later).");
        if (!context.IsInteractive || context.IsAgent)
        {
            return;
        }
        context.Error.Write("Reset the database? [y/N] ");
        var answer = (await context.In.ReadLineAsync(cancellationToken).ConfigureAwait(false))?.Trim().ToLowerInvariant();
        if (answer is not ("y" or "yes"))
        {
            throw new CliProblemException(new CliProblem("cancelled", "notConfirmed", "Not confirmed; nothing changed."));
        }
    }

    /// <summary>Drops and recreates the <c>aronia</c> database inside the project's own container, leaving the container and volume.</summary>
    internal static async Task ResetPostgresAsync(CliContext context, string runtime, string name, int port, CancellationToken cancellationToken)
    {
        var hostNetwork = await UsesHostNetworkAsync(context, runtime, cancellationToken).ConfigureAwait(false);
        var portText = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var insidePort = hostNetwork ? portText : "5432";
        foreach (var (tool, arguments) in new (string, string[])[]
        {
            ("dropdb", ["exec", name, "dropdb", "-U", "postgres", "-p", insidePort, "--if-exists", "--force", "aronia"]),
            ("createdb", ["exec", name, "createdb", "-U", "postgres", "-p", insidePort, "aronia"]),
        })
        {
            var (exit, text) = await RunToEndAsync(runtime, arguments, cancellationToken).ConfigureAwait(false);
            if (exit != 0)
            {
                throw new CliProblemException(new CliProblem("internal", "processFailed", $"Couldn't reset the database in {name} ({tool}): {text.Trim()}"));
            }
        }
    }

    /// <summary>
    /// The host's SQLite file for <c>--reset</c>: named by the host's configuration (<c>ConnectionStrings:aronia</c>, or the
    /// starter's <c>Data:Root</c> and default), never by aronia.json. Refuses one outside the project (resolving symlinks)
    /// and names the file. A file that doesn't exist yet is returned; <see cref="ResetSqliteFile"/> treats it as already empty.
    /// </summary>
    internal static string SqliteDatabasePath(CliContext context, ProjectConfig config)
    {
        var host = config.DevHost ?? config.Directory;
        string? connection = null;
        string? dataRoot = null;
        string? namedIn = null;
        foreach (var fileName in new[] { "appsettings.Development.json", "appsettings.json" })
        {
            var path = Path.Combine(host, fileName);
            if (!File.Exists(path))
            {
                continue;
            }
            JsonObject? json;
            try
            {
                json = JsonNode.Parse(File.ReadAllText(path), documentOptions: new System.Text.Json.JsonDocumentOptions
                {
                    CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                }) as JsonObject;
            }
            catch (System.Text.Json.JsonException e)
            {
                throw new CliProblemException(new CliProblem("usage", "badConfig", $"{context.Display(path)} isn't valid: {e.Message}"));
            }
            if (connection is null && NestedValue(json, "ConnectionStrings", "aronia") is { Length: > 0 } value)
            {
                connection = value;
                namedIn = path;
            }
            if (dataRoot is null && NestedValue(json, "Data", "Root") is { Length: > 0 } root)
            {
                dataRoot = root;
            }
        }
        string file;
        if (connection is not null)
        {
            var dataSource = SqliteDataSource(connection);
            if (dataSource is null)
            {
                throw new CliProblemException(new CliProblem("usage", "badConfig",
                    $"ConnectionStrings:aronia in {context.Display(namedIn!)} names no SQLite file (Data Source). Delete the database file yourself, or give its path there."));
            }
            file = Path.GetFullPath(dataSource, host);
        }
        else
        {
            // The starter's own configuration: Data:Root, else data/aronia.db in the host project.
            var root = dataRoot is null ? Path.Combine(host, "data") : Path.GetFullPath(dataRoot, host);
            file = Path.Combine(root, "aronia.db");
        }
        var project = ResolvePath(config.Directory);
        var resolved = ResolvePath(file);
        var relative = Path.GetRelativePath(project, resolved);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            throw new CliProblemException(new CliProblem("usage", "badConfig",
                $"The host's SQLite database is {file}, outside the project (resolved: {resolved}). Delete that file (with its -wal and -shm) yourself, or keep the database under the project."));
        }
        return file;
    }

    /// <summary>The full path with every existing symlink along it resolved, so a link inside the project to a file outside isn't mistaken for one inside.</summary>
    private static string ResolvePath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? Path.DirectorySeparatorChar.ToString();
        var current = root;
        foreach (var part in full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(current, part);
            FileSystemInfo? info = Directory.Exists(candidate) ? new DirectoryInfo(candidate) : File.Exists(candidate) ? new FileInfo(candidate) : null;
            if (info?.LinkTarget is not null)
            {
                try
                {
                    current = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? candidate;
                    continue;
                }
                catch (IOException)
                {
                    // A dangling link: keep its path and let the containment check decide.
                }
            }
            current = candidate;
        }
        return current;
    }

    private static string? NestedValue(JsonObject? json, string section, string key)
    {
        if (json is null)
        {
            return null;
        }
        foreach (var (name, value) in json)
        {
            if (!name.Equals(section, StringComparison.OrdinalIgnoreCase) || value is not JsonObject nested)
            {
                continue;
            }
            foreach (var (innerName, inner) in nested)
            {
                if (innerName.Equals(key, StringComparison.OrdinalIgnoreCase) && inner is JsonValue scalar && scalar.TryGetValue<string>(out var text))
                {
                    return text;
                }
            }
        }
        return null;
    }

    private static string? SqliteDataSource(string connection)
    {
        foreach (var part in connection.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            if (equals < 0)
            {
                continue;
            }
            var key = part[..equals].Trim();
            if (!key.Equals("Data Source", StringComparison.OrdinalIgnoreCase) && !key.Equals("DataSource", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("Filename", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var value = part[(equals + 1)..].Trim();
            if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            {
                value = value[1..^1];
            }
            return value.Length > 0 ? value : null;
        }
        return null;
    }

    /// <summary>Deletes a SQLite database file and its <c>-wal</c> and <c>-shm</c> logs; uploaded files stay.</summary>
    internal static void ResetSqliteFile(CliOutput log, string file)
    {
        var existed = false;
        foreach (var path in new[] { file, file + "-wal", file + "-shm" })
        {
            if (File.Exists(path))
            {
                existed = true;
                File.Delete(path);
            }
        }
        log.Note(existed ? $"Database: deleted {file} (and its -wal and -shm logs)." : $"Database: there was no SQLite database file at {file} yet; starting from an empty database.");
    }

    /// <summary>
    /// The environment the front end's dev server runs in: its port, the host's URL and the revalidate secret, as Aspire
    /// gives them, and Astro's anonymous telemetry off (other front ends ignore the variable).
    /// </summary>
    internal static Dictionary<string, string> WebEnvironment(int port, string baseUrl, string secret) => new()
    {
        ["PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["ARONIA_URL"] = baseUrl,
        ["ARONIA_REVALIDATE_SECRET"] = secret,
        ["ASTRO_TELEMETRY_DISABLED"] = "1",
    };

    /// <summary>
    /// The environment the host runs in under <c>dotnet watch</c>: development, the container's database (none with SQLite storage, whose file the host's own configuration names), the development
    /// token, and (with a front end) the revalidate webhook and, for a model with one site, the site's origin and preview address
    /// (the front end's URL, or the host's own when it renders the site itself, so GET /sites gives front ends their absolute
    /// URLs and previews open there), wired as Aspire does.
    /// </summary>
    internal static Dictionary<string, string> HostEnvironment(int? pgPort, string token, string baseUrl, string? webUrl, string secret, string? site = null, string? locale = null)
    {
        var environment = new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Development",
            ["DOTNET_WATCH_RESTART_ON_RUDE_EDIT"] = "true",
            // dotnet watch would inject its browser-refresh script and WebSocket into every HTML response; the host's own
            // pages (the admin, sign-in) refuse both by their CSP, and nothing on them needs it (the admin is prebuilt).
            ["DOTNET_WATCH_SUPPRESS_BROWSER_REFRESH"] = "1",
            ["Aronia__Authoring__DevelopmentToken"] = token,
            ["Aronia__Media__BaseUrl"] = baseUrl,
        };
        if (pgPort is not null)
        {
            environment["ConnectionStrings__aronia"] = $"Host=127.0.0.1;Port={pgPort};Username=postgres;Password=postgres;Database=aronia";
        }
        if (webUrl is not null)
        {
            environment["Aronia__Webhooks__Endpoints__web__Url"] = $"{webUrl}/__aronia/revalidate";
            environment["Aronia__Webhooks__Endpoints__web__Secret"] = secret;
            environment["Aronia__Webhooks__Endpoints__web__Kind"] = "revalidate";
        }
        if (site is not null)
        {
            // The site is public at the front end, and previewed there: the admin's preview pane, preview links (MCP's
            // preview_link, aronia cs preview) and the assistant open its standard preview route. Without a front end
            // (Razor, or --no-web) the host is where the site is served and previewed.
            var siteUrl = webUrl ?? baseUrl;
            var prefix = locale is null ? $"Aronia__Sites__{site}__" : $"Aronia__Sites__{site}__Locales__{locale}__";
            environment[prefix + "Origin"] = siteUrl;
            environment[prefix + "PreviewUrl"] = siteUrl;
        }
        return environment;
    }

    /// <summary>
    /// Applies the seed plan. A plan that fails is printed and aronia dev goes on (the host and front end keep running),
    /// so the plan can be fixed and applied with <c>aronia seed</c>.
    /// </summary>
    internal static async Task<bool> SeedAsync(CliContext context, CliOutput log, string baseUrl, string token, string seedPlan, CancellationToken cancellationToken)
    {
        try
        {
            var connection = Connection.Open(context, log, baseUrl, agent: false);
            connection.Client.Token = token;
            var plan = PlanFile.Read(context, seedPlan);
            await PlanAssets.UploadAsync(connection, plan, cancellationToken).ConfigureAwait(false);
            var applied = await Exec.RunAsync(connection, "plans.apply", new JsonObject { ["plan"] = plan }, new ExecOptions(), cancellationToken).ConfigureAwait(false);
            var changed = applied.Data?["steps"]?.AsArray().Count(s => (string?)s?["outcome"] != "unchanged") ?? 0;
            log.Note($"Seed: {context.Display(seedPlan)} applied ({changed} step(s) changed{((bool?)applied.Data?["published"] == true ? ", published" : "")})");
            foreach (var warning in applied.Data?["warnings"]?.AsArray() ?? [])
            {
                log.Note($"Seed: warning: {(string?)warning?["message"]}");
            }
            return true;
        }
        catch (Exception e) when (e is CliProblemException or HttpRequestException && !cancellationToken.IsCancellationRequested)
        {
            var problem = e is CliProblemException p ? p.Problem : new CliProblem("unavailable", "hostUnavailable", e.Message);
            log.Note($"Seed: {context.Display(seedPlan)} failed: {problem.Message}{(problem.Hint is { } hint ? " " + hint : "")}");
            log.Note($"Seed: the rest keeps running; fix the plan and apply it with {Invocation.Prefix} seed.");
            return false;
        }
    }

    /// <summary>
    /// Keeps the repository's skill (<c>.claude/skills/aronia</c>, when there is one) in step with the host: it is
    /// checked at start and whenever the host's catalog or schema changes (a model change rebuilds and restarts it).
    /// </summary>
    private static async Task KeepSkillAsync(CliContext context, CliOutput log, string baseUrl, string token, string folder, Func<Command> root, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        string? seen = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (File.Exists(Path.Combine(folder, "SKILL.md")))
                {
                    var meta = JsonNode.Parse(await http.GetStringAsync(new Uri(baseUrl + "/api/authoring/v1/meta"), cancellationToken).ConfigureAwait(false));
                    var hashes = $"{(string?)meta?["catalogHash"]} {(string?)meta?["schemaHash"]}";
                    if (hashes != seen)
                    {
                        var connection = Connection.Open(context, log, baseUrl, agent: false);
                        connection.Client.Token = token;
                        await RefreshSkillAsync(context, log, connection, folder, root(), cancellationToken).ConfigureAwait(false);
                        seen = hashes;
                    }
                }
            }
            catch (Exception e) when (e is CliProblemException or HttpRequestException or System.Text.Json.JsonException or IOException ||
                                      (e is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // The host is restarting (dotnet watch); it is asked again.
            }
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Rewrites the skill in <paramref name="folder"/> when it is stale (generated from another catalog or schema) and
    /// unedited; an edited one is left alone with doctor's warning. Returns the state it found.
    /// </summary>
    internal static async Task<string> RefreshSkillAsync(CliContext context, CliOutput log, Connection connection, string folder, Command root, CancellationToken cancellationToken)
    {
        var skill = await Skill.SkillCommands.GenerateAsync(connection, root, cancellationToken).ConfigureAwait(false);
        var state = Skill.SkillCommands.State(folder, skill);
        if (state == "stale")
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "SKILL.md"), skill.SkillMd, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(folder, "reference.md"), skill.ReferenceMd, cancellationToken).ConfigureAwait(false);
            log.Note($"Skill: {context.Display(folder)} was stale; rewrote it for the current model and catalog.");
        }
        else if (state == "edited")
        {
            log.Note($"Skill: {context.Display(folder)} has local edits, so it may describe an old model. Overwrite it with {Invocation.Prefix} skill install --force.");
        }
        return state;
    }

    /// <summary>
    /// Whether Postgres runs on the host's network: on Linux with rootless Podman, whose published ports (slirp4netns or
    /// pasta) stall mid-sized results for a delayed-ACK interval (about 40 ms for 8 to 32 KB). <c>ARONIA_DEV_HOST_NETWORK</c>
    /// set to 1 or 0 decides instead.
    /// </summary>
    internal static async Task<bool> UsesHostNetworkAsync(CliContext context, string runtime, CancellationToken cancellationToken)
    {
        if (context.GetEnvironmentVariable("ARONIA_DEV_HOST_NETWORK") is { Length: > 0 } setting)
        {
            return setting is "1" or "true";
        }
        if (!OperatingSystem.IsLinux() || !Path.GetFileName(runtime).StartsWith("podman", StringComparison.Ordinal))
        {
            return false;
        }
        var (exit, rootless) = await RunToEndAsync(runtime, ["info", "--format", "{{.Host.Security.Rootless}}"], cancellationToken).ConfigureAwait(false);
        return exit == 0 && rootless.Trim() == "true";
    }

    /// <summary>
    /// Postgres in its container, started and answering on <paramref name="port"/>: the project's own container when it was set
    /// up for this port and network, otherwise a new one over the same volume. A port something else listens on is refused.
    /// </summary>
    internal static async Task EnsurePostgresAsync(CliContext context, string runtime, string name, int port, CancellationToken cancellationToken)
    {
        var hostNetwork = await UsesHostNetworkAsync(context, runtime, cancellationToken).ConfigureAwait(false);
        var portText = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var (exists, setup) = await RunToEndAsync(runtime, ["container", "inspect", "-f", "{{.HostConfig.NetworkMode}} {{json .HostConfig.PortBindings}} {{json .Config.Cmd}}", name],
            cancellationToken).ConfigureAwait(false);
        var current = hostNetwork
            ? setup.StartsWith("host ", StringComparison.Ordinal) && setup.Contains($"\"port={portText}\"", StringComparison.Ordinal)
            : !setup.StartsWith("host ", StringComparison.Ordinal) && setup.Contains($"\"HostPort\":\"{portText}\"", StringComparison.Ordinal);
        if (exists == 0 && !current)
        {
            // A container from an earlier run on another --pg-port or network: recreate it (the data volume stays).
            context.Error.WriteLine($"Postgres: {name} was set up differently; recreating it on 127.0.0.1:{port}{(hostNetwork ? " (host network)" : "")} (the volume {name}-pgdata keeps the data).");
            var (removed, removeText) = await RunToEndAsync(runtime, ["rm", "-f", name], cancellationToken).ConfigureAwait(false);
            if (removed != 0)
            {
                throw new CliProblemException(new CliProblem("internal", "processFailed", $"Couldn't recreate {name} on port {port}: {removeText.Trim()}",
                    Hint: $"Remove it yourself ({Path.GetFileName(runtime)} rm -f {name}) or use its port with --pg-port."));
            }
            exists = 1;
        }
        if (exists != 0 || !await IsRunningAsync(runtime, name, cancellationToken).ConfigureAwait(false))
        {
            CheckPortIsFree(port);
        }
        await StartPostgresAsync(runtime, name, port, hostNetwork, create: exists != 0, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Refuses a port that is in use before a container is started on it. A container on the host's network starts whether
    /// its port is free or not, and the host would be given whatever answers there.
    /// </summary>
    private static void CheckPortIsFree(int port)
    {
        if (port is < 1 or > IPEndPoint.MaxPort)
        {
            throw new CliProblemException(new CliProblem("usage", "badInput", $"--pg-port {port} isn't a port.", Hint: $"Use one from 1 to {IPEndPoint.MaxPort}."));
        }
        using var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.Start();
        }
        catch (SocketException exception) when (exception.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            throw new CliProblemException(new CliProblem("usage", "portInUse", $"Something else is using port {port} on 127.0.0.1, so Postgres can't listen on it.",
                Hint: PortHint(port)));
        }
        catch (SocketException)
        {
            // This process may not listen there (a privileged port, say); the container runtime may.
        }
    }

    private static string PortHint(int port) => $"Free port {port}, or use another one: {Invocation.Prefix} dev --pg-port <port> (or \"dev.pgPort\" in aronia.json).";

    private static async Task<bool> IsRunningAsync(string runtime, string name, CancellationToken cancellationToken)
    {
        var (exit, running) = await RunToEndAsync(runtime, ["container", "inspect", "-f", "{{.State.Running}}", name], cancellationToken).ConfigureAwait(false);
        return exit == 0 && running.StartsWith("true", StringComparison.Ordinal);
    }

    /// <summary>
    /// Starts the container and waits until its own Postgres is ready. Something else can still take the port between
    /// <see cref="CheckPortIsFree"/> and Postgres binding it, so a server that answers on the port proves nothing. The question goes to
    /// the Unix socket inside the container instead, where only its own Postgres answers, and Postgres opens that socket after
    /// its TCP ones: it exits when it can't listen on any. The image's init phase answers there too, with no listen addresses.
    /// </summary>
    internal static async Task StartPostgresAsync(string runtime, string name, int port, bool hostNetwork, bool create, CancellationToken cancellationToken)
    {
        var portText = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string[] network = hostNetwork ? ["--network", "host"] : ["-p", $"127.0.0.1:{port}:5432"];
        string[] settings = hostNetwork ? ["-c", $"port={portText}", "-c", "listen_addresses=127.0.0.1"] : [];
        // Its log says why Postgres didn't start, and journald, Podman's default on many systems, drops lines on a busy machine. Docker
        // and Podman both take json-file. The container is kept between runs, so its log has a limit.
        string[] logging = ["--log-driver", "json-file", "--log-opt", "max-size=10m"];
        var (started, text) = create
            ? await RunToEndAsync(runtime, ["run", "-d", "--name", name, .. logging, "-e", "POSTGRES_PASSWORD=postgres", "-e", "POSTGRES_DB=aronia", .. network,
                "-v", $"{name}-pgdata:/var/lib/postgresql", "docker.io/library/postgres:18", .. settings], cancellationToken).ConfigureAwait(false)
            : await RunToEndAsync(runtime, ["start", name], cancellationToken).ConfigureAwait(false);
        if (started != 0)
        {
            throw new CliProblemException(new CliProblem("internal", "processFailed", $"Postgres didn't start: {text.Trim()}",
                Hint: $"Check {Path.GetFileName(runtime)}. {PortHint(port)}"));
        }
        string[] ask = ["exec", name, "psql", "-U", "postgres", "-d", "aronia", "-p", hostNetwork ? portText : "5432", "-Atwc",
            "SELECT 'listening' WHERE current_setting('listen_addresses') <> ''"];
        var answer = "";
        for (var i = 0; i < 120; i++)
        {
            (var answered, answer) = await RunToEndAsync(runtime, ask, cancellationToken).ConfigureAwait(false);
            if (answered == 0 && answer.StartsWith("listening", StringComparison.Ordinal))
            {
                return;
            }
            if (!await IsRunningAsync(runtime, name, cancellationToken).ConfigureAwait(false))
            {
                var (_, lines) = await RunToEndAsync(runtime, ["logs", "--tail", "10", name], cancellationToken).ConfigureAwait(false);
                throw new CliProblemException(new CliProblem("internal", "processFailed", $"Postgres in {name} exited before it was ready. Its last log lines:\n{lines.Trim()}",
                    Hint: $"If the log says the address is already in use, something else took the port. {PortHint(port)}"));
            }
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }
        throw new CliProblemException(new CliProblem("unavailable", "timeout", $"Postgres in {name} didn't become ready. Its last answer: {answer.Trim()}"));
    }

    /// <summary>Starts a child process whose output is copied to stderr, each line prefixed with its name, and given to <paramref name="read"/>.</summary>
    private static Process Start(CliContext context, string label, string file, IReadOnlyList<string> arguments, string directory, IReadOnlyDictionary<string, string> environment, Action<string>? read = null)
    {
        var info = new ProcessStartInfo(file) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        foreach (var (key, value) in environment)
        {
            info.Environment[key] = value;
        }
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var gate = new object();
        void Copy(string? line)
        {
            if (line is not null)
            {
                lock (gate)
                {
                    context.Error.WriteLine($"[{label}] {line}");
                }
                read?.Invoke(line);
            }
        }
        process.OutputDataReceived += (_, e) => Copy(e.Data);
        process.ErrorDataReceived += (_, e) => Copy(e.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static async Task<(int ExitCode, string Output)> RunToEndAsync(string file, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        Process process;
        try
        {
            process = Process.Start(info)!;
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new CliProblemException(new CliProblem("usage", "noContainerRuntime", $"Couldn't run {file}: {exception.Message}",
                Hint: "Install Podman or Docker (or set ARONIA_CONTAINER_CLI), or use aspire run."));
        }
        using var _ = process;
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return (process.ExitCode, await stdout.ConfigureAwait(false) + await stderr.ConfigureAwait(false));
    }

    private static string? FindOnPath(string name)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, OperatingSystem.IsWindows() ? name + ".exe" : name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }
}
