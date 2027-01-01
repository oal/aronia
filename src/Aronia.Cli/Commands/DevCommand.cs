using System.CommandLine;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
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
    internal const string StopOnStdinEndOption = "--stop-on-stdin-end";

    // Programs that start aronia dev read these two lines on stderr to follow it, so their text is a contract. They are
    // dev's own lines, without the [label] that its processes' output has.
    internal const string HostReadyLine = "Host: ready";
    internal const string RunningLine = "Running. Press Ctrl+C to stop.";

    public static Command Create(CliContext context, Func<CliOutput> output, Func<Command> root)
    {
        var noWeb = new Option<bool>("--no-web") { Description = "Don't start the front end." };
        var noSeed = new Option<bool>("--no-seed") { Description = "Don't apply the seed plan when the host is ready (an empty database stays empty)." };
        var reset = new Option<bool>("--reset")
        {
            Description = "Start from an empty database (losing all content, local users, passkeys and API tokens; uploaded files stay), then seed as usual unless --no-seed. On a terminal it asks first; elsewhere it stops with what will be lost and needs --confirm with the token a first call returns.",
        };
        var dryRun = new Option<bool>("--dry-run") { Description = "With --reset: show what will be lost and get a confirm token without changing or starting anything." };
        var confirm = new Option<string?>("--confirm")
        {
            Description = "The confirm token from a --dry-run (or a first --reset call) of the same command; a reset needs one when not asked on a terminal.",
            HelpName = "token",
        };
        var pgPort = new Option<int?>("--pg-port") { Description = "The port Postgres listens on, on 127.0.0.1 (default: dev.pgPort in aronia.json, else 55432). Unused with SQLite storage.", HelpName = "port" };
        var stopOnStdinEnd = new Option<bool>(StopOnStdinEndOption)
        {
            Description = "Stop as after Ctrl+C when standard input ends, for a program that starts dev and holds the other end: dev then stops when that program closes it or dies. What arrives on the input is ignored, and dev asks no questions.",
        };
        var command = new Command("dev",
            "Run the project locally without Aspire: Postgres in a container (persistent volume; none for a project with SQLite storage), the host under dotnet watch, the seed when the database is empty, codegen --watch and the front-end dev server. Ctrl+C stops everything and waits until it has; a second Ctrl+C ends at once.")
        {
            noWeb, noSeed, reset, dryRun, confirm, pgPort, stopOnStdinEnd,
        };
        command.SetAction((parse, cancellationToken) => CliRunner.RunAsync(output(), () =>
            RunAsync(context, output(), root, parse.GetValue(noWeb), parse.GetValue(noSeed), parse.GetValue(reset), parse.GetValue(dryRun), parse.GetValue(confirm), parse.GetValue(pgPort),
                context.DevHostNotOursWait, cancellationToken), cancellationToken));
        return command;
    }

    internal const string DevRunVariable = "ARONIA_DEV_RUN";
    internal const string DevRunHeader = "Aronia-Dev-Run";

    private static async Task<int> RunAsync(CliContext context, CliOutput output, Func<Command> root, bool noWeb, bool noSeed, bool reset, bool dryRun,
        string? confirm, int? pgPortOption, TimeSpan hostNotOursWait, CancellationToken cancellationToken)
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
        if (!reset && (dryRun || confirm is not null))
        {
            var flag = dryRun ? "--dry-run" : "--confirm";
            throw new CliProblemException(new CliProblem("usage", "badInput", $"{flag} only applies with --reset.",
                Hint: $"Pass --reset too: {Invocation.Prefix} dev --reset."));
        }
        var web = !noWeb && config.DevWeb is { } w && Directory.Exists(w) ? w : null;
        var name = "aronia-dev-" + new string([.. Path.GetFileName(config.Directory).ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
        var baseUrl = url.ToString().TrimEnd('/');
        // One dev per project: the lock lives outside the project and the system releases it if this process ends, so a
        // second dev (with or without --reset) stops here before starting, changing or stopping anything. On Postgres a
        // second lock on the container's name keeps two projects with the same folder name from sharing (and stopping)
        // one container.
        var lockDirectory = DevLockDirectory.For(context);
        using var projectLock = DevProjectLock.Acquire(config.Directory, lockDirectory, log);
        using DevProjectLock? containerLock = config.Sqlite || projectLock is null ? null : DevProjectLock.AcquireContainer(name, lockDirectory, log);
        CheckHostPortIsFree(url, baseUrl);
        // SQLite storage is a file the host opens itself: no container, and no runtime to need.
        var runtime = config.Sqlite ? null : ContainerRuntime(context);
        var pgPort = ResolvePgPort(pgPortOption, config);
        var token = "aru_dev_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var devRun = "dev_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var secret = "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var webUrl = $"http://localhost:{config.DevWebPort}";

        // What a reset loses is read and confirmed before anything is changed or started, including the container.
        string? sqliteFile = null;
        if (reset)
        {
            if (runtime is null)
            {
                sqliteFile = SqliteDatabasePath(context, config);
                DevSqliteLock.EnsureNotInUse(sqliteFile);
            }
            var facts = await DevReset.ProbeAsync(runtime, name, sqliteFile, cancellationToken).ConfigureAwait(false);
            if (await DevReset.AuthorizeAsync(context, output, log, facts, dryRun, confirm, cancellationToken).ConfigureAwait(false) is { } resetToken)
            {
                output.DryRun = true;
                output.ConfirmToken = resetToken;
                output.Result(facts.ToJson(), "Reset: dry run; nothing changed or started.");
                return ExitCodes.Ok;
            }
            // Time passed while the confirmation was answered: ask again before anything is deleted or started.
            CheckHostPortIsFree(url, baseUrl);
            if (sqliteFile is not null)
            {
                DevSqliteLock.EnsureNotInUse(sqliteFile);
            }
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ownsContainer = false;
        var allChildren = new List<Process>();
        var activeChildren = new List<Process>();
        var hostGate = new object();
        Process? hostProcess = null;
        var changeGate = new SemaphoreSlim(1, 1);
        using var manifestSignal = new SemaphoreSlim(0);
        // Wakes the main loop when the processes it waits for change, so a process added while it waits is waited for too.
        using var childSignal = new SemaphoreSlim(0, 1);
        void WakeChildren()
        {
            try
            {
                childSignal.Release();
            }
            catch (SemaphoreFullException)
            {
            }
        }
        FileSystemWatcher? manifestWatcher = null;
        Task? watcherTask = null;
        (string Id, string? Locale)? only = null;
        CliProblem? stillRunning = null;
        try
        {
            if (runtime is null)
            {
                log.Note("Database: the host's SQLite file (no container)");
                if (reset)
                {
                    CheckHostPortIsFree(url, baseUrl);
                    DevSqliteLock.EnsureNotInUse(sqliteFile!);
                    ResetSqliteFile(log, sqliteFile!);
                }
            }
            else
            {
                log.Note($"Postgres: container {name} (volume {name}-pgdata) on 127.0.0.1:{pgPort}");
                if (reset)
                {
                    CheckHostPortIsFree(url, baseUrl);
                }
                await EnsurePostgresAsync(context, runtime, name, pgPort, stop.Token, () => ownsContainer = true).ConfigureAwait(false);
                if (reset)
                {
                    // Starting or taking over the container may pull an image and wait: ask again before the reset.
                    CheckHostPortIsFree(url, baseUrl);
                    await ResetPostgresAsync(context, runtime, name, pgPort, stop.Token).ConfigureAwait(false);
                    log.Note("Database: reset to an empty database.");
                }
            }

            var initialState = ReadOnlySite(context, config, out var initial);
            only = initialState == OnlySiteState.SingleSite ? initial : null;
            var manifestUnreadable = initialState == OnlySiteState.Unreadable;
            Dictionary<string, string> HostEnvironmentFor((string Id, string? Locale)? site) =>
                HostEnvironment(runtime is null ? null : pgPort, token, baseUrl, web is null ? null : webUrl, secret, site?.Id, site?.Locale, devRun);

            void StartHost()
            {
                foreach (var file in UnfinishedBuild.RemoveFiles(host))
                {
                    log.Note($"Host: removed {context.Display(file)}, which an interrupted build left unfinished.");
                }
                var process = Start(context, "host", "dotnet", ["watch", "run", "--project", host, "--no-launch-profile", "--non-interactive", "--", "--urls", baseUrl], host, HostEnvironmentFor(only));
                lock (hostGate)
                {
                    hostProcess = process;
                    activeChildren.Add(process);
                    allChildren.Add(process);
                }
                WakeChildren();
            }

            async Task StopHostAsync()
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
                    WakeChildren();
                    await StopProcessesAsync([process], StopGrace).ConfigureAwait(false);
                    lock (hostGate)
                    {
                        allChildren.Remove(process);
                    }
                    process.Dispose();
                }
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
                    var previous = only;
                    only = next;
                    var reason = previous is null
                        ? $"the model now has one site ('{next!.Value.Id}')"
                        : next is null
                            ? $"the model no longer has one site (it was '{previous.Value.Id}')"
                            : $"the model's site changed from '{previous.Value.Id}' to '{next.Value.Id}'";
                    log.Note($"Host: {reason}; restarting it with the new site settings.");
                    await StopHostAsync().ConfigureAwait(false);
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
                Stopwatch? notOursSince = null;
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
                            if (await IsOurHostAsync(response, http, baseUrl, token, devRun, ct).ConfigureAwait(false))
                            {
                                log.Note(HostReadyLine);
                                return;
                            }
                            notOursSince ??= Stopwatch.StartNew();
                            if (notOursSince.Elapsed >= hostNotOursWait)
                            {
                                throw HostNotOurs(baseUrl, response, notOursSince.Elapsed);
                            }
                        }
                        else
                        {
                            notOursSince = null;
                        }
                    }
                    catch (HttpRequestException)
                    {
                        // Not listening yet (it builds first).
                        notOursSince = null;
                    }
                    catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // Timed out; try again.
                        notOursSince = null;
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
            CheckHostPortIsFree(url, baseUrl);
            StartHost();
            await WaitForHostReadyAsync(stop.Token).ConfigureAwait(false);

            await SeedAsync(context, log, baseUrl, token, config.SeedPlan, noSeed, stop.Token).ConfigureAwait(false);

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
                    var install = Start(context, "web", npm, ["install", "--no-audit", "--no-fund"], web, new Dictionary<string, string>());
                    lock (hostGate)
                    {
                        activeChildren.Add(install);
                        allChildren.Add(install);
                    }
                    WakeChildren();
                    await install.WaitForExitAsync(stop.Token).ConfigureAwait(false);
                    var installExit = install.ExitCode;
                    lock (hostGate)
                    {
                        activeChildren.Remove(install);
                        allChildren.Remove(install);
                    }
                    WakeChildren();
                    install.Dispose();
                    if (installExit != 0)
                    {
                        throw new CliProblemException(new CliProblem("internal", "processFailed", $"npm install failed in {context.Display(web)} (exit code {installExit})."));
                    }
                }
                log.Note($"Front end: npm run dev at {webUrl}");
                var webProcess = Start(context, "web", npm, ["run", "dev"], web, WebEnvironment(config.DevWebPort, baseUrl, secret));
                lock (hostGate)
                {
                    activeChildren.Add(webProcess);
                    allChildren.Add(webProcess);
                }
                WakeChildren();
            }
            var skill = KeepSkillAsync(context, log, baseUrl, token, config.Directory, root, stop.Token);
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
            log.Note(RunningLine);

            // Until Ctrl+C, or until a child exits on its own (a crash), which stops the rest.
            Task? childWake = null;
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
                if (childWake is null || childWake.IsCompleted)
                {
                    childWake = childSignal.WaitAsync(stop.Token);
                }
                exits.Add(childWake);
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
            // Ctrl+C, SIGTERM or the end of the input.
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
            await StopProcessesAsync(allChildren, StopGrace).ConfigureAwait(false);
            foreach (var child in allChildren)
            {
                child.Dispose();
            }
            if (runtime is not null && ownsContainer && await StopContainerAsync(runtime, name).ConfigureAwait(false) is { } failure)
            {
                stillRunning = new CliProblem("internal", "processFailed", $"Couldn't stop the container {name}, which may still be running: {failure}",
                    Hint: $"Stop it with {Path.GetFileName(runtime)} stop {name}. The data stays in the volume {name}-pgdata.");
                log.Note($"{stillRunning.Message} {stillRunning.Hint}");
            }
            else if (runtime is null || ownsContainer)
            {
                log.Note(runtime is null ? "Stopped (the data stays in the host's SQLite file)." : $"Stopped (the data stays in the volume {name}-pgdata).");
            }
            else if (cancellationToken.IsCancellationRequested)
            {
                log.Note($"Ended before Postgres was started or taken over: the container {name} is as it was.");
            }
        }
        if (stillRunning is not null)
        {
            throw new CliProblemException(stillRunning);
        }
        var stopped = runtime is null || ownsContainer;
        output.Result(runtime is null ? new JsonObject { ["stopped"] = true } : new JsonObject { ["stopped"] = stopped, ["container"] = name, ["volume"] = $"{name}-pgdata" }, stopped ? "stopped" : "ended");
        return 0;
    }

    /// <summary>
    /// Stops the project's container, and returns what the runtime said when the container is still running afterwards. The
    /// stop runs outside the terminal's process group: a second Ctrl+C reaches that whole group, and would end a stop in it
    /// even when <c>aronia dev</c> takes it for the first signal again.
    /// </summary>
    private static async Task<string?> StopContainerAsync(string runtime, string name)
    {
        var said = "";
        // Twice: the wrapper that leaves the group is still in it while it starts, so a signal then ends it.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            (var exit, said) = await RunToEndAsync(runtime, ["stop", name], CancellationToken.None, ownGroup: true).ConfigureAwait(false);
            if (exit == 0)
            {
                return null;
            }
            var (inspected, status) = await RunToEndAsync(runtime, ["container", "inspect", "-f", "{{.State.Status}}", name], CancellationToken.None, ownGroup: true)
                .ConfigureAwait(false);
            // A cancelled start may have made no container, and one that has ended or never ran needs no stop. The status, not
            // State.Running: Podman says false there while the container is still stopping.
            if (inspected == 0 ? status.Trim() is "exited" or "stopped" or "created" or "configured" or "initialized" or "dead" : SaysNoSuchContainer(status))
            {
                return null;
            }
        }
        return said.Trim();
    }

    private static bool SaysNoSuchContainer(string output) =>
        output.Contains("no such container", StringComparison.OrdinalIgnoreCase) || output.Contains("no such object", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Called when a command of the container runtime failed: Ctrl+C reaches the runtime at the same moment as
    /// <c>aronia dev</c>, so it can have exited before the cancellation is seen. A cancelled command is not a failed one.
    /// </summary>
    private static Task LetCancellationArriveAsync(CancellationToken cancellationToken) =>
        cancellationToken.CanBeCanceled ? Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken) : Task.CompletedTask;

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
        // Links resolved, so one inside the project to a file outside isn't mistaken for a file inside.
        string project, resolved;
        try
        {
            project = RealPath.Of(config.Directory);
            resolved = RealPath.Of(file);
        }
        catch (IOException e)
        {
            throw new CliProblemException(new CliProblem("usage", "badConfig", $"The host's SQLite database is {file}, which can't be found: {e.Message}"));
        }
        var relative = Path.GetRelativePath(project, resolved);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            throw new CliProblemException(new CliProblem("usage", "badConfig",
                $"The host's SQLite database is {file}, outside the project (resolved: {resolved}). Delete that file (with its -wal and -shm) yourself, or keep the database under the project."));
        }
        return file;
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
    internal static Dictionary<string, string> HostEnvironment(int? pgPort, string token, string baseUrl, string? webUrl, string secret, string? site = null, string? locale = null, string? devRun = null)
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
        if (devRun is not null)
        {
            environment[DevRunVariable] = devRun;
        }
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
    /// Applies the seed plan on an empty database, according to <paramref name="noSeed"/> and whether the database has
    /// any entry, which it reads through <c>system.hasEntries</c>. Returns whether the plan was applied. A failure of
    /// that check says nothing was seeded and never suggests running <c>aronia seed</c>, which could overwrite content.
    /// A plan that fails is printed and aronia dev goes on (the host and front end keep running), so the plan can be
    /// fixed and applied with <c>aronia seed</c>.
    /// </summary>
    internal static async Task<bool> SeedAsync(CliContext context, CliOutput log, string baseUrl, string token, string seedPlan, bool noSeed, CancellationToken cancellationToken)
    {
        if (noSeed || !File.Exists(seedPlan))
        {
            return false;
        }
        var connection = Connection.Open(context, log, baseUrl, agent: false);
        connection.Client.Token = token;
        bool hasEntries;
        try
        {
            hasEntries = await PlanCommands.HasEntriesAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CliProblemException or HttpRequestException && !cancellationToken.IsCancellationRequested)
        {
            var problem = e is CliProblemException p ? p.Problem : new CliProblem("unavailable", "hostUnavailable", e.Message);
            if (e is CliProblemException { Problem: { Code: "not_found", Reason: "operation" } })
            {
                log.Note($"Seed: nothing was seeded: the host is older than the CLI, so it can't say whether the database is empty. Update the host's packages to {CliOutput.Version}, then start again.");
            }
            else
            {
                log.Note($"Seed: nothing was seeded: couldn't check whether the database is empty: {problem.Message}{(problem.Hint is { } hint ? " " + hint : "")}");
            }
            log.PrintNewWarnings();
            return false;
        }
        if (hasEntries)
        {
            log.Note($"Seed: skipped: the database has entries; apply the seed plan with {Invocation.Prefix} seed.");
            log.PrintNewWarnings();
            return false;
        }
        try
        {
            var plan = PlanFile.Read(context, seedPlan);
            await PlanAssets.UploadAsync(connection, plan, cancellationToken).ConfigureAwait(false);
            var applied = await Exec.RunAsync(connection, "plans.apply", new JsonObject { ["plan"] = plan },
                new ExecOptions { InterruptiblePrompt = true }, cancellationToken).ConfigureAwait(false);
            var changed = applied.Data?["steps"]?.AsArray().Count(s => (string?)s?["outcome"] != "unchanged") ?? 0;
            log.Note($"Seed: {context.Display(seedPlan)} applied ({changed} step(s) changed{((bool?)applied.Data?["published"] == true ? ", published" : "")})");
            log.PrintNewWarnings();
            return true;
        }
        catch (Exception e) when (e is CliProblemException or HttpRequestException && !cancellationToken.IsCancellationRequested)
        {
            var problem = e is CliProblemException p ? p.Problem : new CliProblem("unavailable", "hostUnavailable", e.Message);
            log.Note($"Seed: {context.Display(seedPlan)} failed: {problem.Message}{(problem.Hint is { } hint ? " " + hint : "")}");
            log.Note($"Seed: the rest keeps running; fix the plan and run {Invocation.Prefix} seed.");
            log.PrintNewWarnings();
            return false;
        }
    }

    /// <summary>
    /// Keeps what exists of the repository's agent files (<c>.claude/skills/aronia</c>, <c>.agents/skills/aronia</c> and the
    /// block in <c>AGENTS.md</c>) in step with the host: it is checked at start and whenever the host's catalog or schema
    /// changes (a model change rebuilds and restarts it). It creates nothing and rewrites nothing that is current.
    /// </summary>
    private static async Task KeepSkillAsync(CliContext context, CliOutput log, string baseUrl, string token, string projectDirectory, Func<Command> root, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        string? seen = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (HasAgentFiles(projectDirectory))
                {
                    var meta = JsonNode.Parse(await http.GetStringAsync(new Uri(baseUrl + "/api/authoring/v1/meta"), cancellationToken).ConfigureAwait(false));
                    var hashes = $"{(string?)meta?["catalogHash"]} {(string?)meta?["schemaHash"]}";
                    if (hashes != seen)
                    {
                        var connection = Connection.Open(context, log, baseUrl, agent: false);
                        connection.Client.Token = token;
                        await RefreshProjectAsync(context, log, connection, projectDirectory, root(), cancellationToken).ConfigureAwait(false);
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

    /// <summary>Whether the project has either skill copy or an AGENTS.md block to keep in step.</summary>
    internal static bool HasAgentFiles(string projectDirectory)
    {
        if (Skill.SkillCommands.ProjectFolders(projectDirectory).Any(folder => File.Exists(Path.Combine(folder, "SKILL.md"))))
        {
            return true;
        }
        var agents = Path.Combine(projectDirectory, Skill.AgentsDocument.FileName);
        if (!File.Exists(agents))
        {
            return false;
        }
        try
        {
            return File.ReadLines(agents).Any(line =>
                line.Contains(Skill.AgentsDocument.BeginPrefix, StringComparison.Ordinal) || line.Trim() == Skill.AgentsDocument.EndMarker);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Keeps the existing skill copies and AGENTS.md block of <paramref name="projectDirectory"/> current with the same
    /// checks as <c>skill install</c>: strict UTF-8, links inside the project, writability, and atomic writes that skip a
    /// file that changed meanwhile. It creates nothing, leaves edited files alone with doctor's note, and logs one note
    /// and skips on any failure instead of failing startup. Built here so a write that began is never cancelled.
    /// </summary>
    internal static async Task RefreshProjectAsync(CliContext context, CliOutput log, Connection connection, string projectDirectory, Command root, CancellationToken cancellationToken)
    {
        try
        {
            Skill.GeneratedSkill skill;
            try
            {
                skill = await Skill.SkillCommands.GenerateAsync(connection, root, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is CliProblemException or HttpRequestException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
            {
                log.Note($"Agent files: {Message(e)} Skipped.");
                return;
            }
            var block = Skill.AgentsDocument.Generate();
            var projectRoot = Skill.SkillFrontEnds.GitRoot(projectDirectory) ?? projectDirectory;
            var writes = new List<(string Path, string Display, string Text, Skill.AgentFile? Original, string SuccessNote)>();
            var notes = new List<string>();
            var announced = new HashSet<string>(StringComparer.Ordinal);

            // Check every existing target before writing any of them.
            foreach (var folder in Skill.SkillCommands.ProjectFolders(projectDirectory))
            {
                var skillPath = Path.Combine(folder, "SKILL.md");
                if (!File.Exists(skillPath))
                {
                    continue;
                }
                try
                {
                    var referencePath = Path.Combine(folder, "reference.md");
                    Skill.SkillCommands.CheckInsideProject(context, projectRoot, skillPath);
                    Skill.SkillCommands.CheckInsideProject(context, projectRoot, referencePath);
                    var skillFile = Skill.AgentFiles.Read(skillPath, context.Display(skillPath));
                    if (skillFile is null)
                    {
                        continue;
                    }
                    var referenceFile = Skill.AgentFiles.Read(referencePath, context.Display(referencePath));
                    var state = Skill.SkillCommands.StateOf(skillFile.Text, referenceFile?.Text ?? "", skill);
                    if (state == "stale")
                    {
                        Skill.AgentFiles.CheckWritable(skillFile, skillPath, context.Display(skillPath));
                        Skill.AgentFiles.CheckWritable(referenceFile, referencePath, context.Display(referencePath));
                        var note = $"Skill: {context.Display(folder)} was stale; rewrote it for the current model and catalog.";
                        writes.Add((skillPath, context.Display(skillPath), skill.SkillMd, skillFile, note));
                        writes.Add((referencePath, context.Display(referencePath), skill.ReferenceMd, referenceFile, note));
                    }
                    else if (state == "edited")
                    {
                        notes.Add($"Skill: {context.Display(folder)} has local edits, so it may describe an old model. Overwrite it with {Invocation.Prefix} skill install --force.");
                    }
                }
                catch (Exception e) when (e is CliProblemException or IOException or UnauthorizedAccessException)
                {
                    notes.Add($"Skill: {Message(e)} Skipped.");
                }
            }

            var agents = Path.Combine(projectDirectory, Skill.AgentsDocument.FileName);
            if (File.Exists(agents))
            {
                try
                {
                    Skill.SkillCommands.CheckInsideProject(context, projectRoot, agents);
                    var agentsFile = Skill.AgentFiles.Read(agents, context.Display(agents));
                    if (agentsFile is not null)
                    {
                        var status = Skill.AgentsDocument.State(agentsFile.Text, block);
                        switch (status.State)
                        {
                            case Skill.AgentsBlockState.Stale:
                                Skill.AgentFiles.CheckWritable(agentsFile, agents, context.Display(agents));
                                writes.Add((agents, context.Display(agents), Skill.AgentsDocument.Apply(agentsFile.Text, block), agentsFile,
                                    $"Agents: {context.Display(agents)} was stale; rewrote its aronia block for the current model and catalog."));
                                break;
                            case Skill.AgentsBlockState.Edited:
                                notes.Add($"Agents: {context.Display(agents)} has local edits in its aronia block. Overwrite it with {Invocation.Prefix} skill install --force.");
                                break;
                            case Skill.AgentsBlockState.Malformed:
                                notes.Add($"Agents: {context.Display(agents)} {status.Message} Fix the markers by hand.");
                                break;
                        }
                    }
                }
                catch (Exception e) when (e is CliProblemException or IOException or UnauthorizedAccessException)
                {
                    notes.Add($"Agents: {Message(e)} Skipped.");
                }
            }

            foreach (var note in notes)
            {
                log.Note(note);
            }
            foreach (var (path, display, text, original, successNote) in writes)
            {
                try
                {
                    var outcome = await Skill.AgentFiles.WriteAsync(path, display, text, original).ConfigureAwait(false);
                    if (outcome == Skill.AgentWriteOutcome.Changed)
                    {
                        log.Note($"{display} changed while it was being written; left it as it is.");
                    }
                    else if (outcome == Skill.AgentWriteOutcome.Written && announced.Add(successNote))
                    {
                        log.Note(successNote);
                    }
                }
                catch (Exception e) when (e is CliProblemException or IOException or UnauthorizedAccessException)
                {
                    log.Note($"{Message(e)} Skipped.");
                }
            }
        }
        catch (Exception e) when (e is CliProblemException or IOException or UnauthorizedAccessException)
        {
            log.Note($"Agent files: {Message(e)} Skipped.");
        }
        finally
        {
            log.PrintNewWarnings();
        }
    }

    private static string Message(Exception e) => e is CliProblemException problem ? problem.Problem.Message : e.Message;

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
        if (exit != 0)
        {
            await LetCancellationArriveAsync(cancellationToken).ConfigureAwait(false);
        }
        return exit == 0 && rootless.Trim() == "true";
    }

    /// <summary>
    /// Postgres in its container, started and answering on <paramref name="port"/>: the project's own container when it was set
    /// up for this port and network, otherwise a new one over the same volume. A port something else listens on is refused.
    /// </summary>
    internal static async Task EnsurePostgresAsync(CliContext context, string runtime, string name, int port, CancellationToken cancellationToken, Action? onContainerTaken = null)
    {
        var hostNetwork = await UsesHostNetworkAsync(context, runtime, cancellationToken).ConfigureAwait(false);
        var portText = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var (exists, setup) = await RunToEndAsync(runtime, ["container", "inspect", "-f", "{{.HostConfig.NetworkMode}} {{json .HostConfig.PortBindings}} {{json .Config.Cmd}}", name],
            cancellationToken).ConfigureAwait(false);
        if (exists != 0 && !SaysNoSuchContainer(setup))
        {
            await LetCancellationArriveAsync(cancellationToken).ConfigureAwait(false);
        }
        var current = hostNetwork
            ? setup.StartsWith("host ", StringComparison.Ordinal) && setup.Contains($"\"port={portText}\"", StringComparison.Ordinal)
            : !setup.StartsWith("host ", StringComparison.Ordinal) && setup.Contains($"\"HostPort\":\"{portText}\"", StringComparison.Ordinal);
        if (exists == 0 && !current)
        {
            // A container from an earlier run on another --pg-port or network: recreate it (the data volume stays).
            context.Say($"Postgres: {name} was set up differently; recreating it on 127.0.0.1:{port}{(hostNetwork ? " (host network)" : "")} (the volume {name}-pgdata keeps the data).");
            var (removed, removeText) = await RunToEndAsync(runtime, ["rm", "-f", name], cancellationToken).ConfigureAwait(false);
            if (removed != 0)
            {
                await LetCancellationArriveAsync(cancellationToken).ConfigureAwait(false);
                throw new CliProblemException(new CliProblem("internal", "processFailed", $"Couldn't recreate {name} on port {port}: {removeText.Trim()}",
                    Hint: $"Remove it yourself ({Path.GetFileName(runtime)} rm -f {name}) or use its port with --pg-port."));
            }
            exists = 1;
        }
        if (exists != 0 || !await IsRunningAsync(runtime, name, cancellationToken).ConfigureAwait(false))
        {
            CheckPortIsFree(port);
        }
        // This run now starts or takes over the container: it owns it before the wait for Postgres, so Ctrl+C or a
        // timeout while it starts still stops it on the way out.
        onContainerTaken?.Invoke();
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

    /// <summary>
    /// Refuses a host port something else listens on, before a reset or a container is touched. The listener
    /// that tries the port has no socket option set: .NET already lets it bind beside connections in TIME_WAIT after a stopped dev,
    /// and its <c>ReuseAddress</c> would also set <c>SO_REUSEPORT</c> on Unix, with which it binds beside another listener that has it.
    /// </summary>
    internal static void CheckHostPortIsFree(Uri url, string baseUrl)
    {
        var port = url.Port;
        foreach (var address in HostAddresses(url))
        {
            if (PortIsFree(address, port))
            {
                continue;
            }
            throw new CliProblemException(new CliProblem("usage", "portInUse",
                $"Port {port} is already in use by something else, so the host can't listen at {baseUrl}.",
                Hint: $"Stop what is using port {port}, or use another port for the local environment in aronia.json."));
        }
    }

    private static IEnumerable<IPAddress> HostAddresses(Uri url)
    {
        if (url.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            yield return IPAddress.Loopback;
            yield return IPAddress.IPv6Loopback;
            yield break;
        }
        if (IPAddress.TryParse(url.Host.Trim('[', ']'), out var address))
        {
            yield return address;
            yield break;
        }
        yield return IPAddress.Loopback;
        yield return IPAddress.IPv6Loopback;
    }

    private static bool PortIsFree(IPAddress address, int port)
    {
        try
        {
            using var listener = new TcpListener(address, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException exception) when (exception.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            return false;
        }
        catch (SocketException)
        {
            // This process may not listen there (a privileged port, say), or the address family isn't available; the host may.
            return true;
        }
    }

    /// <summary>
    /// Whether the server at <paramref name="baseUrl"/> accepts <paramref name="token"/> as this run's development
    /// token: a host on an older Aronia package still proves it is ours this way, since it has no
    /// <c>Aronia-Dev-Run</c> header. A refusal (or a failed request) is only false, never proof that the server is
    /// someone else's: a host can have its own development token configured.
    /// </summary>
    internal static async Task<bool> AcceptsDevelopmentTokenAsync(HttpClient http, string baseUrl, string token, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUrl + "/api/authoring/v1/meta"));
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return JsonNode.Parse(body) is JsonObject meta
                && (string?)meta["environment"] == "development"
                && meta["actor"] is JsonObject actor
                && (string?)actor["id"] == "local-developer";
        }
        catch (System.Text.Json.JsonException)
        {
            // Not the host's meta answer.
            return false;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Timed out; the caller asks again.
            return false;
        }
    }

    /// <summary>Whether a <c>/health/ready</c> response carries this run's <c>ARONIA_DEV_RUN</c> value.</summary>
    internal static bool HasDevRunHeader(HttpResponseMessage response, string devRun) =>
        response.Headers.TryGetValues(DevRunHeader, out var values)
        && values.Any(value => string.Equals(value, devRun, StringComparison.Ordinal));

    /// <summary>
    /// Whether the server that answered <c>/health/ready</c> is the host this run started: its response has this run's
    /// <c>Aronia-Dev-Run</c> header, or (for an older host package without the header) it accepts this run's
    /// development token. Anything else is not ours, which the caller waits out before refusing.
    /// </summary>
    internal static async Task<bool> IsOurHostAsync(HttpResponseMessage health, HttpClient http, string baseUrl, string token, string devRun, CancellationToken cancellationToken) =>
        HasDevRunHeader(health, devRun) || await AcceptsDevelopmentTokenAsync(http, baseUrl, token, cancellationToken).ConfigureAwait(false);

    private static CliProblemException HostNotOurs(string baseUrl, HttpResponseMessage response, TimeSpan waited)
    {
        var header = response.Headers.TryGetValues(DevRunHeader, out var values) ? string.Join(", ", values) : null;
        var seen = header is null ? $"no {DevRunHeader} header" : $"{DevRunHeader}: {header} instead of this run's value";
        var seconds = waited.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        return new CliProblemException(new CliProblem("conflict", "hostNotOurs",
            $"The server at {baseUrl} kept answering /health/ready with 200 for {seconds} seconds, but it isn't the host this {Invocation.Prefix} dev run started: its answer had {seen}, and it didn't accept this run's development token.",
            Hint: $"Something else is using the host's port. Stop it, then run {Invocation.Prefix} dev again. If it is this project's host, update its Aronia packages to the version of this command."));
    }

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
            await LetCancellationArriveAsync(cancellationToken).ConfigureAwait(false);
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
                await LetCancellationArriveAsync(cancellationToken).ConfigureAwait(false);
                var (_, lines) = await RunToEndAsync(runtime, ["logs", "--tail", "10", name], cancellationToken).ConfigureAwait(false);
                throw new CliProblemException(new CliProblem("internal", "processFailed", $"Postgres in {name} exited before it was ready. Its last log lines:\n{lines.Trim()}",
                    Hint: $"If the log says the address is already in use, something else took the port. {PortHint(port)}"));
            }
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }
        throw new CliProblemException(new CliProblem("unavailable", "timeout", $"Postgres in {name} didn't become ready. Its last answer: {answer.Trim()}"));
    }

    /// <summary>How long children are given to end after SIGTERM before what is left is killed.</summary>
    internal static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(10);

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int KillOnUnix(int pid, int signal);

    [DllImport("libc", EntryPoint = "setpgid", SetLastError = true)]
    private static extern int SetPgidOnUnix(int pid, int pgid);

    private const int SigTerm = 15;
    private const int SigKill = 9;

    /// <summary>
    /// The hidden wrapper <see cref="Start"/> runs on Unix before the real child: it makes itself a process group
    /// leader (<c>setpgid(0, 0)</c>), starts the child in that group with a non-terminal stdin, watches its own stdin
    /// pipe for the parent's end and stops its group then, and otherwise waits for the child's exit code.
    /// </summary>
    internal static async Task<int> RunInOwnGroupAsync(string file, IReadOnlyList<string> arguments)
    {
        if (SetPgidOnUnix(0, 0) != 0)
        {
            throw new CliProblemException(new CliProblem("internal", "processFailed",
                $"Couldn't start a process group for {file}: {Marshal.GetLastPInvokeError()}."));
        }
        // The parent's SIGTERM stops the child group; the wrapper stays until its child ends (or the parent kills the
        // group after the grace). A terminal hangup is the parent's to handle; its pipe closes when it dies.
        using var ignoreTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => context.Cancel = true);
        using var ignoreHup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, context => context.Cancel = true);
        var info = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardInput = true };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        Process? started;
        try
        {
            started = Process.Start(info);
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            Console.Error.WriteLine($"aronia: couldn't start {file}: {exception.Message}");
            return 127;
        }
        if (started is null)
        {
            return 127;
        }
        using var child = started;
        // A child in a background process group reading the terminal would get SIGTTIN, so its stdin is a pipe nothing is
        // written to. It stays open while the wrapper lives: some watchers (esbuild's, Tailwind's) end when their stdin does.
        var exited = child.WaitForExitAsync();
        if (!Console.IsInputRedirected)
        {
            // Only the parent's pipe (Start redirects it) watches for the parent's end; a terminal here isn't read.
            await exited.ConfigureAwait(false);
            return child.ExitCode;
        }
        var input = Console.OpenStandardInput();
        using var inputWatch = new CancellationTokenSource();
        var inputEnded = Task.Run(async () =>
        {
            var buffer = new byte[256];
            try
            {
                while (await input.ReadAsync(buffer, inputWatch.Token).ConfigureAwait(false) > 0)
                {
                }
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (IOException)
            {
                return true;
            }
        });
        if (await Task.WhenAny(exited, inputEnded).ConfigureAwait(false) == inputEnded && await inputEnded.ConfigureAwait(false))
        {
            var group = Environment.ProcessId;
            _ = KillOnUnix(-group, SigTerm);
            await Task.Delay(StopGrace).ConfigureAwait(false);
            _ = KillOnUnix(-group, SigKill);
            return 137;
        }
        inputWatch.Cancel();
        await exited.ConfigureAwait(false);
        return child.ExitCode;
    }

    private static bool GroupExists(int group) => KillOnUnix(-group, 0) == 0 || Marshal.GetLastPInvokeError() != 3;

    private static void SignalProcessTree(Process process, int signal)
    {
        var group = GroupExists(process.Id);
        if (group)
        {
            _ = KillOnUnix(-process.Id, signal);
        }
        else if (!HasExited(process))
        {
            // Before the wrapper has called setpgid its group doesn't exist yet: signal the process itself.
            _ = KillOnUnix(process.Id, signal);
        }
    }

    /// <summary>
    /// Stops the child processes this run started: on Unix (each is its own process group) SIGTERM to every group (or
    /// to the process before its wrapper has made the group), a moment's grace, then SIGKILL to what is left, and it
    /// waits until every group and process has ended (bounded). Windows keeps .NET's whole-tree kill. Only these
    /// processes' groups are signalled.
    /// </summary>
    internal static async Task StopProcessesAsync(IReadOnlyList<Process> processes, TimeSpan grace)
    {
        if (processes.Count == 0)
        {
            return;
        }
        if (OperatingSystem.IsWindows())
        {
            foreach (var process in processes)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (InvalidOperationException)
                {
                    // It exited meanwhile.
                }
            }
            foreach (var process in processes)
            {
                try
                {
                    await process.WaitForExitAsync(CancellationToken.None).WaitAsync(StopWait).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is InvalidOperationException or TimeoutException)
                {
                    // It exited meanwhile, or the bound passed.
                }
            }
            return;
        }
        var groups = processes.Select(process => process.Id).Distinct().ToList();
        foreach (var process in processes)
        {
            SignalProcessTree(process, SigTerm);
        }
        var graceUntil = DateTime.UtcNow + grace;
        while (DateTime.UtcNow < graceUntil && processes.Any(process => GroupExists(process.Id) || !HasExited(process)))
        {
            await Task.Delay(25).ConfigureAwait(false);
        }
        foreach (var process in processes)
        {
            SignalProcessTree(process, SigKill);
        }
        var waitUntil = DateTime.UtcNow + StopWait;
        foreach (var process in processes)
        {
            if (HasExited(process))
            {
                continue;
            }
            var remaining = waitUntil - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(remaining).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or TimeoutException)
            {
                // It exited meanwhile, or the bound passed.
            }
        }
        // The killed children end at once; wait until none of the groups (descendants included) is left, within a bound.
        while (DateTime.UtcNow < waitUntil && groups.Any(GroupExists))
        {
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    /// <summary>Starts a child process whose output is copied to stderr, each line prefixed with its name.</summary>
    internal static Process Start(CliContext context, string label, string file, IReadOnlyList<string> arguments, string directory, IReadOnlyDictionary<string, string> environment)
    {
        if (!OperatingSystem.IsWindows())
        {
            var found = file.Contains('/')
                ? File.Exists(Path.IsPathRooted(file) ? file : Path.Combine(directory, file))
                : FindOnPath(file) is not null;
            if (!found)
            {
                throw new CliProblemException(new CliProblem("not_found", "commandNotFound",
                    $"Couldn't start {file}: it isn't on the PATH.", Hint: $"Install {file} and make sure it is on the PATH."));
            }
        }
        var (executable, command) = OperatingSystem.IsWindows() ? (file, arguments) : InOwnGroup(file, arguments);
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            // It stays open while dev runs: some watchers end when their input does.
            RedirectStandardInput = !OperatingSystem.IsWindows() || DevTermination.WatchesInput.Value,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in command)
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
            }
        }
        process.OutputDataReceived += (_, e) => Copy(e.Data);
        process.ErrorDataReceived += (_, e) => Copy(e.Data);
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new CliProblemException(new CliProblem("not_found", "commandNotFound",
                $"Couldn't start {file}: {exception.Message}", Hint: $"Install {file} and make sure it is on the PATH."));
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    /// <summary>
    /// The command and arguments that run <paramref name="file"/> in a process group of its own on Unix: this
    /// installation of the CLI runs its hidden group wrapper, which makes itself the group leader and then runs it.
    /// </summary>
    private static (string Executable, IReadOnlyList<string> Arguments) InOwnGroup(string file, IReadOnlyList<string> arguments)
    {
        var self = Environment.ProcessPath ?? "aronia";
        var selfFile = Path.GetFileName(self);
        var direct = selfFile.Equals("aronia", StringComparison.OrdinalIgnoreCase) || selfFile.Equals("aronia.exe", StringComparison.OrdinalIgnoreCase)
            || selfFile.Equals("Aronia.Cli", StringComparison.OrdinalIgnoreCase) || selfFile.Equals("Aronia.Cli.exe", StringComparison.OrdinalIgnoreCase);
        var command = new List<string>();
        string executable;
        if (!direct && File.Exists(Path.Combine(AppContext.BaseDirectory, "aronia.dll")))
        {
            executable = Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? self
                : Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
            command.Add(Path.Combine(AppContext.BaseDirectory, "aronia.dll"));
        }
        else
        {
            executable = self;
        }
        command.AddRange(["__dev-group", "--", file]);
        command.AddRange(arguments);
        return (executable, command);
    }

    /// <param name="ownGroup">
    /// Out of the terminal's process group, so Ctrl+C doesn't reach it. On Unix it still ends with this process, since the
    /// group wrapper ends it when its stdin closes. A dev that watches its own input always does this on Unix.
    /// </param>
    internal static async Task<(int ExitCode, string Output)> RunToEndAsync(string file, IReadOnlyList<string> arguments, CancellationToken cancellationToken,
        bool ownGroup = false)
    {
        var watchesInput = DevTermination.WatchesInput.Value;
        var wrapped = (ownGroup || watchesInput) && !OperatingSystem.IsWindows();
        var (executable, command) = wrapped ? InOwnGroup(file, arguments) : (file, arguments);
        var info = new ProcessStartInfo(executable)
        {
            RedirectStandardInput = wrapped || watchesInput,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (ownGroup && OperatingSystem.IsWindows())
        {
            info.CreateNewProcessGroup = true;
        }
        foreach (var argument in command)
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
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (watchesInput)
        {
            // A terminal's Ctrl+C reaches this process too, but the end of the input reaches only dev. A container start left
            // running (it may be pulling the image) would start the container after dev has stopped it.
            await StopProcessesAsync([process], StopWait).ConfigureAwait(false);
            throw;
        }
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
