using System.CommandLine;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Codegen;
using Aronia.Cli.Config;
using Aronia.Cli.Host;
using Aronia.Cli.Manifest;
using Aronia.Cli.Output;
using Aronia.Cli.Skill;

namespace Aronia.Cli.Commands;

/// <summary>
/// <c>aronia doctor</c> (docs/spec/11-dx-testing.md#aronia-doctor): what's wrong and what to run. Each finding has a
/// severity (<c>ok</c>, <c>info</c>, <c>warning</c>, <c>error</c>) and, when something is to be done, a <c>fix</c> command.
/// It exits 0 unless a finding is an error (exit code 5).
/// </summary>
internal static class DoctorCommand
{
    /// <summary>A consumer this many events behind, or with an event waiting this long, is lagging.</summary>
    private const long LagEvents = 1000;

    /// <summary>How many matching published redirects <c>system.status</c> shows at most (<c>StoredRedirectLimit</c> in the core).</summary>
    private const int RedirectLimit = 50;
    private static readonly TimeSpan LagAge = TimeSpan.FromMinutes(5);

    public static Command Create(CliContext context, Func<CliOutput> output, Func<Command> root)
    {
        var command = new Command("doctor",
            "Check the setup: CLI and server versions, each environment's reachability and sign-in, the schema, the manifest and aronia.gen.ts, the skill, event consumers' lag, the scheduler, the Query API, preview URLs and stored redirects. Each finding has a severity and a fix.");
        Verb.Local(command, output, async (parse, ct) =>
        {
            var findings = new JsonArray();
            void Add(string check, string severity, string message, string? fix = null, string? environment = null)
            {
                var finding = new JsonObject { ["check"] = check, ["severity"] = severity, ["message"] = message, ["fix"] = fix is null ? null : CliProblem.Command(fix) };
                if (environment is not null)
                {
                    finding["environment"] = environment;
                }
                findings.Add((JsonNode)finding);
            }

            var config = ProjectConfig.Find(context);
            Add("cli", "ok", $"aronia {CliOutput.Version}.");
            if (config is null)
            {
                Add("config", "warning", "There is no aronia.json here or above, so there are no environments to check.", Invocation.Command("doctor") + "  # in the project");
            }
            else
            {
                Add("config", "ok", $"{context.Display(config.Path)} names {config.Environments.Count} environment(s).");
                foreach (var warning in config.Warnings)
                {
                    Add("config", "warning", warning, null);
                }
                CheckFiles(context, config, Add);
            }

            var chosen = parse.GetValue(Common.Env);
            var names = chosen is not null ? [chosen] : config?.Environments.Keys.ToList() ?? [];
            foreach (var name in names)
            {
                await CheckEnvironmentAsync(context, output(), name, root, config, Add, ct).ConfigureAwait(false);
            }
            var counts = findings.GroupBy(f => (string?)f!["severity"]).ToDictionary(g => g.Key ?? "", g => g.Count());
            var text = new StringBuilder();
            foreach (var finding in findings)
            {
                var mark = (string?)finding!["severity"] switch { "ok" => "ok  ", "info" => "info", "warning" => "warn", _ => "FAIL" };
                text.Append($"[{mark}] {(finding["environment"] is { } env ? env + ": " : "")}{finding["message"]}");
                if (finding["fix"]?["command"] is { } fix)
                {
                    text.Append($"\n       fix: {fix}");
                }
                text.Append('\n');
            }
            output().Result(new JsonObject { ["findings"] = findings, ["errors"] = counts.GetValueOrDefault("error"), ["warnings"] = counts.GetValueOrDefault("warning") }, text.ToString().TrimEnd());
            return counts.GetValueOrDefault("error") > 0 ? ExitCodes.Conflict : ExitCodes.Ok;
        });
        return command;
    }

    /// <summary>The project's files: the manifest and whether aronia.gen.ts is generated from it.</summary>
    private static void CheckFiles(CliContext context, ProjectConfig config, Action<string, string, string, string?, string?> add)
    {
        if (config.ManifestPath is not { } manifestPath)
        {
            add("manifest", "info", "aronia.json names no model project, so there is no manifest to check.", null, null);
            return;
        }
        if (!File.Exists(manifestPath))
        {
            add("manifest", "error", $"{context.Display(manifestPath)} doesn't exist.", $"dotnet build {context.Display(config.ModelDirectory!)}", null);
            return;
        }
        try
        {
            var loaded = ManifestLoader.FromFile(manifestPath, context);
            add("manifest", "ok", $"{context.Display(manifestPath)} ({Short(loaded.Manifest.Hash)}).", null, null);
            var expected = TypeScriptGenerator.Generate(loaded.Manifest);
            var target = config.CodegenOutput ?? context.ResolvePath(CodegenCommand.DefaultOutput);
            if (config.CodegenOutput is null && !File.Exists(target))
            {
                add("codegen", "ok", $"The project has no codegen: aronia.json names no codegen.output and there is no {context.Display(target)}.", null, null);
                return;
            }
            var current = File.Exists(target) ? File.ReadAllText(target).Replace("\r\n", "\n", StringComparison.Ordinal) : null;
            if (current == expected.Replace("\r\n", "\n", StringComparison.Ordinal))
            {
                add("codegen", "ok", $"{context.Display(target)} is current.", null, null);
            }
            else
            {
                add("codegen", "warning", $"{context.Display(target)} is {(current is null ? "missing" : "out of date with the manifest")}.", Invocation.Command("codegen"), null);
            }
        }
        catch (CliProblemException e)
        {
            // A manifest this CLI is too old to read needs a newer CLI: building the model again changes nothing.
            var fix = e.Problem.Reason is "unsupportedManifest" or "unsupportedFieldKind"
                ? Invocation.UpdateCommand() : $"dotnet build {context.Display(config.ModelDirectory!)}";
            add("manifest", "error", e.Problem.Message, fix, null);
        }
    }

    private static async Task CheckEnvironmentAsync(CliContext context, CliOutput output, string name, Func<Command> root, ProjectConfig? config,
        Action<string, string, string, string?, string?> add, CancellationToken ct)
    {
        Connection connection;
        try
        {
            connection = Connection.Open(context, output, name);
        }
        catch (CliProblemException e)
        {
            add("environment", "error", e.Problem.Message, null, name);
            return;
        }
        using (connection)
        {
            try
            {
                var health = await connection.Client.SendAsync(HttpMethod.Get, "api/query/v1/health", null, null, ct).ConfigureAwait(false);
                add("reachable", "ok", $"{connection.BaseUrl} answers; the Query API serves public reads without a token.", null, name);
                _ = health;
            }
            catch (CliProblemException e)
            {
                add("reachable", "error", e.Problem.Message, null, name);
                return;
            }
            MetaInfo meta;
            try
            {
                await connection.SignInAsync(ct).ConfigureAwait(false);
                meta = await connection.MetaAsync(ct).ConfigureAwait(false);
            }
            catch (CliProblemException e) when (e.Problem.Reason == "invalidToken" && context.GetEnvironmentVariable("ARONIA_TOKEN") is not { Length: > 0 })
            {
                // Tokens are stored per URL, and every project starts on http://localhost:5180.
                add("signedIn", "warning",
                    $"The stored token isn't valid on {connection.BaseUrl}: most likely a token from an earlier project on the same URL, whose database is gone. Sign in again to replace it.",
                    Invocation.Command($"login --env {name}"), name);
                return;
            }
            catch (CliProblemException e)
            {
                add("signedIn", e.Problem.Code == "unauthenticated" ? "warning" : "error", e.Problem.Message, Invocation.Command($"login --env {name}"), name);
                return;
            }
            if (connection.SignedInAgain)
            {
                add("signedInAgain", "info",
                    "The stored token wasn't valid here (a token from an earlier project on the same URL): it was replaced with the local developer's.", null, name);
            }
            add("signedIn", "ok", $"Signed in as {meta.ActorLabel} ({meta.Environment}).", null, name);
            switch (VersionComparison.Compare(meta.Version, CliOutput.Version))
            {
                case null:
                    add("version", "info", $"The server reports Aronia version '{meta.Version}' and this CLI is {CliOutput.Version}: the versions can't be compared.", null, name);
                    break;
                case 0:
                    add("version", "ok", $"The server runs Aronia {meta.Version}; the catalog ({Short(meta.CatalogHash)}) binds.", null, name);
                    break;
                case < 0:
                    add("version", "warning", Connection.VersionWarning(meta.Version)!, $"update the host's Aronia packages to {CliOutput.Version}", name);
                    break;
                default:
                    var target = VersionComparison.StripBuildMetadata(meta.Version);
                    add("version", "warning", Connection.VersionWarning(meta.Version)!, Invocation.UpdateCommand(target), name);
                    break;
            }

            try
            {
                var schema = await SchemaCommands.StatusAsync(connection, ct).ConfigureAwait(false);
                if ((bool?)schema["upToDate"] == true)
                {
                    add("schema", "ok", $"The schema is applied ({Short((string?)schema["hash"])}).", null, name);
                }
                else
                {
                    add("schema", "warning", $"{schema["pending"]} schema step(s) are pending.", Invocation.Command($"schema apply --env {name}"), name);
                }
                if (schema["retired"] is JsonArray { Count: > 0 } retired)
                {
                    add("schemaRetired", "info", $"Retired, served until pruned: {string.Join(", ", retired.Select(r => (string?)r))}.", Invocation.Command($"schema plan --env {name}"), name);
                }
                if (config?.ManifestPath is { } manifestPath && File.Exists(manifestPath))
                {
                    var local = ManifestLoader.FromFile(manifestPath, context).Manifest.Hash;
                    if (local != (string?)schema["hash"])
                    {
                        add("manifestHost", connection.IsLoopback ? "warning" : "info",
                            $"The host runs a different model ({Short((string?)schema["hash"])}) than the manifest here ({Short(local)}).",
                            connection.IsLoopback ? "restart the host after building the model" : null, name);
                    }
                }
            }
            catch (CliProblemException e)
            {
                add("schema", "error", e.Problem.Message, null, name);
            }

            try
            {
                var status = (await Exec.RunAsync(connection, "system.status", [], new ExecOptions(), ct).ConfigureAwait(false)).Data!;
                var lagging = 0;
                foreach (var consumer in status["consumers"]?.AsArray() ?? [])
                {
                    var pending = (long?)consumer!["pending"] ?? 0;
                    var oldest = consumer["oldestPendingAt"] is JsonValue at && DateTimeOffset.TryParse((string?)at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var time) ? time : (DateTimeOffset?)null;
                    if (pending >= LagEvents || (oldest is { } o && DateTimeOffset.UtcNow - o > LagAge))
                    {
                        lagging++;
                        add("outbox", "warning", $"The consumer '{consumer["name"]}' is {pending}{(pending >= 10_000 ? "+" : "")} events behind{(oldest is { } t ? $" (oldest from {t:u})" : "")}.",
                            "check that a process runs the worker role (Aronia:Roles)", name);
                    }
                }
                if (lagging == 0)
                {
                    add("outbox", "ok", $"{status["consumers"]?.AsArray().Count ?? 0} event consumer(s), none lagging.", null, name);
                }
                add("scheduler", (bool?)status["scheduler"]?["on"] == true ? "ok" : "warning",
                    (bool?)status["scheduler"]?["on"] == true ? "The scheduled-publishing worker runs in this host." : "This host doesn't run the worker role: scheduled changesets and runs wait for a process that does.",
                    (bool?)status["scheduler"]?["on"] == true ? null : "set Aronia:Roles to web,worker on one process", name);
                switch ((string?)status["restored"])
                {
                    case "restored":
                        add("restored", "warning", $"The database belongs to another environment ({status["identity"]?["name"]}, {status["identity"]?["kind"]}): restored mode keeps jobs, webhooks, email and embeddings off.",
                            Invocation.Command("env adopt"), name);
                        break;
                    case "restoredOutboundOn":
                        add("restored", "warning", $"The database was stamped by another environment ({status["identity"]?["name"]}, {status["identity"]?["kind"]}); this production environment's policy keeps outbound work on.",
                            Invocation.Command("env adopt"), name);
                        break;
                    case "no":
                        add("restored", "ok", $"The database is this environment's ({status["identity"]?["name"]}, {status["identity"]?["kind"]}).", null, name);
                        break;
                    default:
                        add("restored", "info", "The host checks no environment identity: not checked.", null, name);
                        break;
                }
                // Where a site and the CMS share an address (docs/spec/03-content-model.md#reserved-addresses-m19): a page that was
                // at one of the CMS's before they did is published and can't be reached.
                foreach (var site in (status["addresses"]?["shared"]?.AsArray() ?? []).Where(s => s?["hostName"] is not null))
                {
                    add("sharedHostName", "info",
                        $"The site '{site!["site"]}' and the CMS share {site["hostName"]}: scripts on the site's pages run where editors are signed in, and no page can be at the CMS's addresses (/admin, /api, /auth, /oauth, /mcp, /.well-known, and /health where the host renders the site).",
                        "give the CMS a host name of its own: set Aronia:Admin:Origin and Aronia:Identity:Issuer in the host's configuration", name);
                }
                foreach (var page in status["addresses"]?["reserved"]?.AsArray() ?? [])
                {
                    add("reservedAddress", "warning",
                        $"The page {page!["entry"]} is published at {page["path"]} in '{page["site"]}' ({page["locale"]}), but {page["address"]} belongs to {((string?)page["address"] == "/__aronia" ? "the site's front end" : "the CMS there")}: visitors don't get the page, and publishing it again is refused.",
                        "give the page another slug and publish it" + ((string?)page["address"] == "/__aronia" ? "" : ", or give the CMS a host name of its own (Aronia:Admin:Origin and Aronia:Identity:Issuer)"), name);
                }
                var redirects = status["redirects"]?.AsArray() ?? [];
                foreach (var redirect in redirects)
                {
                    add("redirectFrom", "warning",
                        $"The redirect {redirect!["entry"]} in '{redirect["site"]}' is from '{redirect["from"]}', which has a query or fragment: a redirect is from a path only, and publishing it again is refused until those characters are left out.",
                        "edit the redirect's from to the path without the query or fragment and publish it", name);
                }
                if ((bool?)status["redirectsTruncated"] == true)
                {
                    add("redirectFrom", "warning",
                        $"Only the first {RedirectLimit} published redirects whose 'from' has a query or fragment are shown.",
                        "edit and publish these redirects without the query or fragment, then run doctor again to see the rest", name);
                }
                if (status["connections"] is JsonObject pools)
                {
                    var (operations, reads, other) = ((int?)pools["operations"] ?? 0, (int?)pools["reads"] ?? 0, (int?)pools["other"] ?? 0);
                    var (max, reserved) = ((int?)pools["serverMax"] ?? 0, (int?)pools["reserved"] ?? 0);
                    var exceeds = (bool?)pools["exceeds"] == true;
                    add("connections", exceeds ? "warning" : "ok",
                        $"The host may open {operations + reads + other} connections ({reads} connections for reads, {operations} for operations, {other} other); the database takes {max - reserved} ({max} max_connections less {reserved} reserved)."
                            + (exceeds ? " A burst can make it refuse connections." : ""),
                        exceeds ? "lower Maximum Pool Size in the host's connection string, or raise max_connections" : null, name);
                }
                // The storage provider's own words on its database (SQLite's backups and file, a schema newer than the host's).
                foreach (var finding in status["storage"]?["findings"]?.AsArray() ?? [])
                {
                    add((string?)finding!["check"] ?? "storage", (string?)finding["status"] ?? "info", (string?)finding["message"] ?? "", (string?)finding["fix"], name);
                }
            }
            catch (CliProblemException e)
            {
                add("outbox", "warning", e.Problem.Message, null, name);
            }

            try
            {
                // The site's event handlers (docs/spec/10-platform.md#event-handlers): parked events wait for someone to
                // replay them, a failing event holds its handler back, and a handler no longer declared keeps its cursor.
                var handlers = (await Exec.RunAsync(connection, "handlers.list", [], new ExecOptions(), ct).ConfigureAwait(false)).Data?["items"]?.AsArray() ?? [];
                var problems = 0;
                foreach (var handler in handlers)
                {
                    var handlerName = (string?)handler!["name"] ?? "";
                    if ((bool?)handler["declared"] != true)
                    {
                        problems++;
                        add("handlers", "warning", $"The event handler '{handlerName}' is no longer declared; its cursor and parked events remain.",
                            Invocation.Command($"handlers forget {handlerName}"), name);
                    }
                    if ((int?)handler["parked"] is > 0 and var parked)
                    {
                        problems++;
                        add("handlers", "warning", $"The event handler '{handlerName}' has {parked} parked event(s).",
                            Invocation.Command($"handlers failures {handlerName}") + $"  # then {Invocation.Prefix} handlers replay {handlerName}", name);
                    }
                    if (handler["waitingOn"] is JsonObject waiting)
                    {
                        problems++;
                        var attempts = (int?)waiting["attempts"] ?? 0;
                        var on = (string?)waiting["reason"] is null
                            ? $"waits on a failing event ({attempts} attempt(s))"
                            : "waits for another operation to handle an event" + (attempts > 0 ? $" (it also failed on it {attempts} time(s))" : "");
                        add("handlers", "warning", $"The event handler '{handlerName}' {on}: {(string?)waiting["error"]}",
                            Invocation.Command($"handlers failures {handlerName}"), name);
                    }
                }
                if (problems == 0)
                {
                    add("handlers", "ok", $"{handlers.Count} event handler(s), none failing.", null, name);
                }
            }
            catch (CliProblemException e)
            {
                add("handlers", "info", e.Problem.Message, null, name);
            }

            try
            {
                // The admin assistant (docs/spec/08-agents.md#the-admin-assistant-m22), when the host adds it: on, or why not.
                var assistant = (await connection.Client.SendAsync(HttpMethod.Get, "api/authoring/v1/assistant", null, null, ct).ConfigureAwait(false)).Json;
                var models = string.Join(", ", (assistant?["models"]?.AsArray() ?? []).Select(m => (string?)m));
                if ((bool?)assistant?["on"] == true)
                {
                    add("assistant", "ok", $"The admin assistant is on (models: {models})" + (assistant?["budget"] is JsonObject ? ", with a daily budget per person." : ", without a daily budget."), null, name);
                }
                else
                {
                    add("assistant", "warning", $"The admin assistant is added but off: {(string?)assistant?["off"]}", (string?)assistant?["offFix"] ?? "configure a model under Aronia:Assistant:Models", name);
                }
            }
            catch (CliProblemException e) when (e.Problem.Code is "not_found" or "refused")
            {
                // Not added (or not for this token): nothing to say.
            }
            catch (CliProblemException e)
            {
                add("assistant", "info", e.Problem.Message, null, name);
            }

            try
            {
                // Where each site is public comes from the host's configuration per environment (Aronia:Sites:{site}:Origin, or
                // each locale's with a host per locale); a production site without one has no absolute URLs for sitemaps and
                // canonical links, and a locale without its own host can't be picked by URL.
                var sites = (await Exec.RunAsync(connection, "sites.list", [], new ExecOptions(), ct).ConfigureAwait(false)).Data?["items"]?.AsArray() ?? [];
                var production = meta.Environment == "production";
                var missing = new List<string>();
                var perLocaleKeys = new List<string>();
                foreach (var site in sites)
                {
                    var id = (string?)site?["id"] ?? "";
                    if ((string?)site?["urlStrategy"] == "hostPerLocale")
                    {
                        var origins = site?["origins"] as JsonObject;
                        foreach (var locale in (site?["locales"]?.AsArray() ?? []).Select(l => (string?)l).OfType<string>().Where(l => origins?[l] is null))
                        {
                            missing.Add($"'{id}' ({locale})");
                            perLocaleKeys.Add($"Aronia:Sites:{id}:Locales:{locale}:Origin");
                        }
                    }
                    else if (site?["origin"] is null)
                    {
                        missing.Add($"'{id}'");
                        perLocaleKeys.Add($"Aronia:Sites:{id}:Origin");
                    }
                }
                if (missing.Count > 0)
                {
                    add("siteOrigin", production ? "warning" : "info",
                        $"No origin for {string.Join(", ", missing)}{(production ? " on this production host" : "")}: front ends can't build absolute URLs (sitemaps, canonical links) from GET /sites{(perLocaleKeys.Any(k => k.Contains(":Locales:", StringComparison.Ordinal)) ? ", and a locale served on its own host without one can't be resolved by URL (only by path with its locale)" : "")}.",
                        $"set {perLocaleKeys[0]} (such as https://www.example.com) in the host's configuration", name);
                }
                else
                {
                    add("siteOrigin", "ok", $"Origins: {string.Join(", ", sites.Select(Described))}.", null, name);
                }
                static string Described(JsonNode? s) =>
                    ((string?)s!["urlStrategy"] == "hostPerLocale" && s["origins"] is JsonObject origins
                        ? $"{(string?)s["id"]} {string.Join(" ", origins.Select(o => $"{o.Key} {(string?)o.Value}"))}"
                        : $"{(string?)s["id"]} {(string?)s["origin"]}") + ((bool?)s["indexable"] == true ? "" : " (not indexable)");

                // Where each site is previewed is the host's too (Aronia:Sites:{site}:PreviewUrl, else its origin).
                var unpreviewed = sites.Where(s => s?["preview"] is null).Select(s => (string?)s?["id"]).OfType<string>().ToList();
                add("preview", unpreviewed.Count > 0 ? "info" : "ok",
                    unpreviewed.Count > 0
                        ? $"No preview address for {string.Join(", ", unpreviewed.Select(s => $"'{s}'"))}: the admin's preview and {Invocation.Prefix} cs preview give a token only."
                        : $"Previews: {string.Join(", ", sites.Select(s => $"{(string?)s?["id"]} {(string?)s?["preview"]}"))}.",
                    unpreviewed.Count > 0 ? $"set Aronia:Sites:{unpreviewed[0]}:PreviewUrl (the front end's origin) or Aronia:Sites:{unpreviewed[0]}:Origin in the host's configuration" : null, name);
            }
            catch (CliProblemException e)
            {
                add("siteOrigin", "warning", e.Problem.Message, null, name);
            }

            add("cors", "info", "Aronia sets no CORS policy: the Query API is read server-side by the front end, or through the host's own CORS configuration.", null, name);

            GeneratedSkill? generatedSkill = null;
            async Task<GeneratedSkill> GeneratedAsync()
            {
                generatedSkill ??= await SkillCommands.GenerateAsync(connection, root(), ct).ConfigureAwait(false);
                return generatedSkill;
            }
            var projectDirectory = config?.Directory;
            IReadOnlyList<string> projectFolders = projectDirectory is null ? [] : SkillCommands.ProjectFolders(projectDirectory);
            var userFolders = SkillCommands.UserFolders(context);
            var projectHasSkill = projectFolders.Any(folder => File.Exists(Path.Combine(folder, "SKILL.md")));
            var userHasSkill = userFolders.Any(folder => File.Exists(Path.Combine(folder, "SKILL.md")));
            var block = AgentsDocument.Generate();
            var agentsPath = projectDirectory is null ? null : Path.Combine(projectDirectory, AgentsDocument.FileName);
            AgentsBlockStatus? blockStatus = null;
            if (agentsPath is not null)
            {
                var agentsText = File.Exists(agentsPath) ? await File.ReadAllTextAsync(agentsPath, ct).ConfigureAwait(false) : null;
                blockStatus = AgentsDocument.State(agentsText, block);
            }
            // Nothing at all means the project doesn't use the agent files: say nothing. A partial set is info, stale or
            // edited files are warnings, and user copies alone never complain about missing project files.
            var projectHasAgentFiles = projectHasSkill || blockStatus is { State: not AgentsBlockState.Missing };
            if (projectHasAgentFiles)
            {
                foreach (var folder in projectFolders)
                {
                    var skill = await GeneratedAsync().ConfigureAwait(false);
                    var state = SkillCommands.State(folder, skill);
                    var severity = state == "current" ? "ok" : state == "missing" ? "info" : "warning";
                    add("skill", severity, $"The skill in {context.Display(folder)} is {state}.",
                        state == "current" ? null : Invocation.Command($"skill install{(state == "edited" ? " --force" : "")}"), name);
                }
                var currentAgentsPath = agentsPath!;
                var status = blockStatus!;
                var stateName = SkillCommands.BlockStateName(status.State);
                var message = status.State == AgentsBlockState.Malformed
                    ? $"{context.Display(currentAgentsPath)} {status.Message}"
                    : $"The Aronia block in {context.Display(currentAgentsPath)} is {stateName}.";
                var severityName = status.State == AgentsBlockState.Current ? "ok" : status.State == AgentsBlockState.Missing ? "info" : "warning";
                add("agentsMd", severityName, message,
                    status.State switch
                    {
                        AgentsBlockState.Current => null,
                        AgentsBlockState.Edited => Invocation.Command("skill install --force"),
                        AgentsBlockState.Malformed => $"fix the aronia markers in {context.Display(currentAgentsPath)}, then run {Invocation.Command("skill install")}",
                        _ => Invocation.Command("skill install"),
                    }, name);
            }

            if (projectHasSkill && userHasSkill)
            {
                // Refreshing the user's copy would keep it in front of the project's: it is to be removed instead.
                if (SkillCommands.Overriding(context) is { } overriding)
                {
                    add("skill", "warning", overriding, $"remove {context.Display(userFolders.First(folder => File.Exists(Path.Combine(folder, "SKILL.md"))))}", name);
                }
            }
            else
            {
                foreach (var folder in userFolders)
                {
                    if (!File.Exists(Path.Combine(folder, "SKILL.md")))
                    {
                        continue;
                    }
                    var skill = await GeneratedAsync().ConfigureAwait(false);
                    var state = SkillCommands.State(folder, skill);
                    add("skill", state == "current" ? "ok" : "warning", $"The skill in {context.Display(folder)} is {state}.",
                        state == "current" ? null : Invocation.Command($"skill install --user{(state == "edited" ? " --force" : "")}"), name);
                }
            }
            foreach (var rootFolder in SkillCommands.GitRootSkillFolders(connection.Config))
            {
                if (!File.Exists(Path.Combine(rootFolder, "SKILL.md")))
                {
                    continue;
                }
                var skill = await GeneratedAsync().ConfigureAwait(false);
                var state = SkillCommands.State(rootFolder, skill);
                add("skillRoot", state == "current" ? "ok" : "warning", $"The skill at the repository root ({context.Display(rootFolder)}) is {state}.",
                    state == "current" ? null : Invocation.Command($"skill install --out {Aronia.Cli.Output.ShellText.Quote(context.Display(rootFolder))}{(state == "edited" ? " --force" : "")}"), name);
            }
            if (SkillCommands.GitRootAgentsFile(connection.Config) is { } rootAgents && File.Exists(rootAgents))
            {
                var text = await File.ReadAllTextAsync(rootAgents, ct).ConfigureAwait(false);
                var rootBlockStatus = AgentsDocument.State(text, block);
                if (rootBlockStatus.State != AgentsBlockState.Missing)
                {
                    var state = SkillCommands.BlockStateName(rootBlockStatus.State);
                    var message = rootBlockStatus.State == AgentsBlockState.Malformed
                        ? $"{context.Display(rootAgents)} {rootBlockStatus.Message}"
                        : $"The Aronia block in {context.Display(rootAgents)} at the repository root is {state}.";
                    add("agentsMdRoot", rootBlockStatus.State == AgentsBlockState.Current ? "ok" : "warning", message,
                        rootBlockStatus.State switch
                        {
                            AgentsBlockState.Current => null,
                            AgentsBlockState.Malformed => $"fix the aronia markers in {context.Display(rootAgents)}",
                            _ => $"write the current block into {context.Display(rootAgents)} with {Invocation.Command("skill print --agents --text")}",
                        }, name);
                }
            }
        }
    }

    private static string Short(string? hash) => hash is null ? "none" : hash.Length > 15 ? hash[..15] + "…" : hash;
}
