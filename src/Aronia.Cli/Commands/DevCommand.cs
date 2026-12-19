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
        var pgPort = new Option<int>("--pg-port") { Description = "The port Postgres listens on, on 127.0.0.1 (default 55432). Unused with SQLite storage.", DefaultValueFactory = _ => 55432, HelpName = "port" };
        var command = new Command("dev",
            "Run the project locally without Aspire: Postgres in a container (persistent volume; none for a project with SQLite storage), the host under dotnet watch, the seed, codegen --watch and the front-end dev server. Ctrl+C stops everything.")
        {
            noWeb, noSeed, pgPort,
        };
        command.SetAction((parse, cancellationToken) => CliRunner.RunAsync(output(), () =>
            RunAsync(context, output(), root, parse.GetValue(noWeb), parse.GetValue(noSeed), parse.GetValue(pgPort), cancellationToken), cancellationToken));
        return command;
    }

    private static async Task<int> RunAsync(CliContext context, CliOutput output, Func<Command> root, bool noWeb, bool noSeed, int pgPort, CancellationToken cancellationToken)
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
        var name = "aronia-dev-" + new string([.. Path.GetFileName(config.Directory).ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
        var baseUrl = url.ToString().TrimEnd('/');
        var token = "aru_dev_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var secret = "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var webUrl = $"http://localhost:{config.DevWebPort}";

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var children = new List<Process>();
        try
        {
            if (runtime is null)
            {
                log.Note("Database: the host's SQLite file (no container)");
            }
            else
            {
                log.Note($"Postgres: container {name} (volume {name}-pgdata) on 127.0.0.1:{pgPort}");
                await EnsurePostgresAsync(context, runtime, name, pgPort, stop.Token).ConfigureAwait(false);
            }

            var only = OnlySite(context, config);
            var hostEnvironment = HostEnvironment(runtime is null ? null : pgPort, token, baseUrl, web is null ? null : webUrl, secret, only?.Id, only?.Locale);
            log.Note($"Host: dotnet watch in {context.Display(host)} at {baseUrl}");
            children.Add(Start(context, "host", "dotnet", ["watch", "run", "--project", host, "--no-launch-profile", "--non-interactive", "--", "--urls", baseUrl], host, hostEnvironment));
            await WaitForHostAsync(baseUrl, children[0], stop.Token).ConfigureAwait(false);
            log.Note("Host: ready");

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
                children.Add(Start(context, "web", npm, ["run", "dev"], web, WebEnvironment(config.DevWebPort, baseUrl, secret)));
            }
            var skill = KeepSkillAsync(context, log, baseUrl, token, Path.Combine(config.Directory, ".claude", "skills", "aronia"), root, stop.Token);
            log.Note("Running. Press Ctrl+C to stop.");

            // Until Ctrl+C, or until a child exits on its own (a crash), which stops the rest.
            var exits = children.Select(c => c.WaitForExitAsync(stop.Token)).ToList();
            if (codegen is not null)
            {
                exits.Add(codegen);
            }
            exits.Add(skill);
            await Task.WhenAny([.. exits, Task.Delay(Timeout.Infinite, stop.Token)]).ConfigureAwait(false);
            var crashed = children.FirstOrDefault(c => c.HasExited);
            if (crashed is not null && !cancellationToken.IsCancellationRequested)
            {
                throw new CliProblemException(new CliProblem("internal", "processFailed", $"A process aronia dev started exited (exit code {crashed.ExitCode}).",
                    Hint: "Its output is above."));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Ctrl+C.
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            foreach (var child in children)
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

    /// <summary>
    /// The model's site when it declares exactly one (from the committed manifest): the one the front end serves, so its
    /// origin is the front end's URL; with a host per locale, its default locale's origin (the other locales have none in
    /// development, so they are read by path with their locale). Null otherwise (which site a front end serves isn't
    /// known then).
    /// </summary>
    internal static (string Id, string? Locale)? OnlySite(CliContext context, ProjectConfig config)
    {
        if (config.ManifestPath is not { } path || !File.Exists(path))
        {
            return null;
        }
        try
        {
            return ManifestLoader.FromFile(path, context).Manifest.Sites is [{ } only]
                ? (only.Id, only.UrlStrategy == "hostPerLocale" ? only.DefaultLocale ?? only.Locales.FirstOrDefault() : null)
                : null;
        }
        catch (CliProblemException)
        {
            return null;
        }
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
    /// (the front end's URL, so GET /sites gives front ends their absolute URLs and previews open there), wired as Aspire does.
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
            if (site is not null)
            {
                // The site is public at the front end, and previewed there: the admin's preview pane, preview links (MCP's
                // preview_link, aronia cs preview) and the assistant open its standard preview route.
                var prefix = locale is null ? $"Aronia__Sites__{site}__" : $"Aronia__Sites__{site}__Locales__{locale}__";
                environment[prefix + "Origin"] = webUrl;
                environment[prefix + "PreviewUrl"] = webUrl;
            }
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

    private static string PortHint(int port) => $"Free port {port}, or use another one: {Invocation.Prefix} dev --pg-port <port>.";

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
        var (started, text) = create
            ? await RunToEndAsync(runtime, ["run", "-d", "--name", name, "-e", "POSTGRES_PASSWORD=postgres", "-e", "POSTGRES_DB=aronia", .. network,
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

    private static async Task WaitForHostAsync(string baseUrl, Process host, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        for (var i = 0; i < 600; i++)
        {
            if (host.HasExited)
            {
                throw new CliProblemException(new CliProblem("internal", "processFailed", $"The host exited (exit code {host.ExitCode}) before it was ready.", Hint: "Its output is above."));
            }
            try
            {
                using var response = await http.GetAsync(new Uri(baseUrl + "/health/ready"), cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // Not listening yet (it builds first).
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Timed out; try again.
            }
            await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
        }
        throw new CliProblemException(new CliProblem("unavailable", "timeout", $"The host didn't become ready at {baseUrl}/health/ready."));
    }

    /// <summary>Starts a child process whose output is copied to stderr, each line prefixed with its name.</summary>
    private static Process Start(CliContext context, string label, string file, IReadOnlyList<string> arguments, string directory, IReadOnlyDictionary<string, string> environment)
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
