using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;
using Aronia.Cli.Output;

namespace Aronia.Cli.Commands;

/// <summary><c>login</c>, <c>logout</c>, <c>whoami</c>, <c>token …</c>, <c>connections …</c>, <c>clients …</c>, <c>users …</c> and <c>roles</c> (docs/spec/08-agents.md#install-and-connect).</summary>
internal static class AccessCommands
{
    public static IEnumerable<Command> Create(CliContext context, Func<CliOutput> output)
    {
        yield return Login(context, output);
        yield return Logout(context, output);
        yield return WhoAmI(context, output);
        yield return Token(context, output);
        yield return Connections(context, output);
        yield return Clients(context, output);
        yield return Users(context, output);
        yield return Roles(context, output);
    }

    private static Command Login(CliContext context, Func<CliOutput> output)
    {
        var token = new Option<string?>("--token") { Description = "Sign in with a personal access token (aru_…) instead; - reads it from stdin.", HelpName = "token" };
        var agent = new Option<bool>("--agent") { Description = "Store the token as the one coding agents use (aronia mcp, or the CLI run by an agent). With a browser sign-in, the agent's token is minted with it." };
        var browser = new Option<bool>("--browser") { Description = "Sign in through the browser even where the local developer identity would do (a development host on loopback)." };
        var noBrowser = new Option<bool>("--no-browser") { Description = "Don't open a browser: print the sign-in URL to open yourself (a headless machine that can still reach this one's loopback)." };
        var timeout = new Option<int?>("--timeout") { Description = "How long to wait for the browser, in seconds (default 300).", HelpName = "seconds" };
        var admin = new Option<bool>("--admin") { Description = "With a browser sign-in, also ask for the admin scope (users, roles, tokens, webhooks; as far as your roles allow)." };
        var device = new Option<bool>("--device") { Description = "Sign in with a code you enter on another device (the device flow), for a machine without a browser. Used on its own when no browser can be opened." };
        var command = new Command("login",
            "Sign in to an environment. With a personal access token (--token); in a development environment over loopback, as the local developer (POST /auth/local); elsewhere through the browser (OAuth with PKCE on a loopback redirect, as the host's first-party CLI client), or with a code entered on another device (--device); the tokens are refreshed when they expire. On a development host over loopback, other commands sign in as the local developer by themselves when no token is stored, or when the stored one isn't valid there (a token from an earlier project on the same URL).")
        {
            token, agent, browser, noBrowser, timeout, admin, device,
        };
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var asAgent = parse.GetValue(agent);
            StoredToken stored;
            StoredToken? person = null;
            var signedInWith = "browser";
            if (parse.GetValue(token) is { } given)
            {
                var secret = (given == "-" ? context.In.ReadLine() ?? "" : given).Trim();
                connection.Client.Token = secret;
                var meta = await connection.MetaAsync(ct).ConfigureAwait(false);
                stored = new StoredToken
                {
                    Token = secret,
                    TokenId = meta.Actor.Token?.ToString(),
                    Actor = meta.Actor.Id,
                    Client = meta.Actor.Client,
                    Agent = meta.Actor.Agent,
                    SavedAt = DateTimeOffset.UtcNow,
                };
                if (asAgent && !meta.Actor.Agent)
                {
                    output().Warnings.Add($"This token isn't an agent's: an agent using it writes the shared draft directly. Create one with agent: true ({Invocation.Prefix} token create --agent).");
                }
            }
            else
            {
                StoredToken? local = null;
                if (connection.IsLoopback && !parse.GetValue(browser) && !parse.GetValue(device))
                {
                    try
                    {
                        local = await connection.LocalLoginAsync(asAgent ? Connection.AgentClient : Connection.CliClient, asAgent, ct).ConfigureAwait(false);
                    }
                    catch (CliProblemException e) when (e.Problem.Reason == "localIdentityNotAllowed")
                    {
                        // Not a development environment: sign in through the browser.
                    }
                }
                if (local is not null)
                {
                    stored = local;
                    connection.Client.Token = stored.Token;
                    await connection.MetaAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    using var oauth = new BrowserSignIn(context, connection.BaseUrl);
                    var endpoints = await oauth.DiscoverAsync(ct).ConfigureAwait(false) ?? throw NeedsToken(connection);
                    var seconds = parse.GetValue(timeout) ?? 300;
                    var scope = parse.GetValue(admin) ? BrowserSignIn.Scope + " admin" : BrowserSignIn.Scope;
                    var wait = TimeSpan.FromSeconds(Math.Clamp(seconds, 5, 3600));
                    person = parse.GetValue(device)
                        ? await oauth.DeviceSignInAsync(endpoints, wait, ct, scope).ConfigureAwait(false)
                        : await oauth.SignInAsync(endpoints, !parse.GetValue(noBrowser), wait, ct, scope).ConfigureAwait(false);
                    signedInWith = parse.GetValue(device) || person.Device ? "device" : "browser";
                    connection.Client.Token = person.Token;
                    var meta = await connection.MetaAsync(ct).ConfigureAwait(false);
                    person = person with { Actor = meta.Actor.Id, TokenId = meta.Actor.Token?.ToString() };
                    // The person's sign-in is kept either way; with --agent the agent's token is minted with it.
                    await connection.Credentials.SaveAsync(connection.BaseUrl, agent: false, person, ct).ConfigureAwait(false);
                    stored = asAgent ? await connection.MintAgentTokenAsync(person, ct).ConfigureAwait(false) : person;
                }
            }
            await connection.Credentials.SaveAsync(connection.BaseUrl, asAgent, stored, ct).ConfigureAwait(false);
            var data = new JsonObject
            {
                ["environment"] = connection.Name,
                ["url"] = connection.BaseUrl.ToString(),
                ["actor"] = output().Actor,
                ["agent"] = asAgent,
                ["method"] = person is not null ? signedInWith : parse.GetValue(token) is not null ? "token" : "local",
                ["tokenId"] = stored.TokenId,
                ["expiresAt"] = stored.ExpiresAt?.ToString("O"),
                ["refreshable"] = stored.RefreshToken is not null,
                ["stored"] = connection.Credentials.Path,
            };
            return Exec.Print(output(), data, text: $"Signed in to {connection.Name} as {output().Actor}{(asAgent ? " (the agent's token)" : "")}.");
        });
        return command;
    }

    private static CliProblemException NeedsToken(Connection connection) => new(new CliProblem("usage", "tokenRequired",
        $"{connection.Name} serves no browser sign-in (no OAuth authorization server) and isn't a development environment reached over loopback.",
        Hint: $"Create a personal access token there ({Invocation.Prefix} token create, signed in elsewhere, or the host's bootstrap command) and pass it with --token, or add AddIdentity() (or AddMcp()) to the host for browser sign-in.",
        Fix: Invocation.Fix($"login --env {connection.Name} --token <aru_…>")));

    private static Command Logout(CliContext context, Func<CliOutput> output)
    {
        var agent = new Option<bool>("--agent") { Description = "Only the agents' token." };
        var command = new Command("logout", "Sign out of an environment: revoke the stored tokens on the host (when it can be reached) and forget them. A browser sign-in's connection is revoked, with the agent token it minted.") { agent };
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var removed = new JsonArray();
            // The agent's token first: a browser sign-in's revoke takes the agent token it minted with it.
            foreach (var asAgent in parse.GetValue(agent) ? new[] { true } : [true, false])
            {
                if (connection.Credentials.Get(connection.BaseUrl, asAgent) is not { } stored)
                {
                    continue;
                }
                var revoked = false;
                if (stored.RefreshToken is not null)
                {
                    // A browser sign-in: revoking its connection revokes its tokens and the agent token it minted.
                    using var oauth = new BrowserSignIn(context, connection.BaseUrl);
                    revoked = await oauth.RevokeAsync(stored, ct).ConfigureAwait(false);
                }
                else if (stored.TokenId is { } id)
                {
                    connection.Client.Token = stored.Token;
                    try
                    {
                        await connection.Client.SendAsync(HttpMethod.Post, HostClient.AuthoringBase + $"tokens/{id}/revoke", new JsonObject(), null, ct).ConfigureAwait(false);
                        revoked = true;
                    }
                    catch (CliProblemException)
                    {
                        // Expired, already revoked or unreachable: forget it anyway.
                    }
                }
                await connection.Credentials.SaveAsync(connection.BaseUrl, asAgent, null, ct).ConfigureAwait(false);
                removed.Add((JsonNode)new JsonObject { ["agent"] = asAgent, ["tokenId"] = stored.TokenId, ["revoked"] = revoked });
            }
            return Exec.Print(output(), new JsonObject { ["environment"] = connection.Name, ["removed"] = removed },
                text: removed.Count == 0 ? $"Not signed in to {connection.Name}." : $"Signed out of {connection.Name}.");
        });
        return command;
    }

    private static Command WhoAmI(CliContext context, Func<CliOutput> output)
    {
        var command = new Command("whoami", "Who you are signed in as in an environment: the actor, its scopes and permissions, the environment's kind, and the server's version (GET /meta).");
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            await connection.SignInAsync(ct).ConfigureAwait(false);
            var meta = await connection.MetaAsync(ct).ConfigureAwait(false);
            var data = JsonSerializer.SerializeToNode(meta, CliJsonContext.Default.MetaInfo)!.AsObject();
            data.Remove("actorLabel");
            return Exec.Print(output(), data,
                text: $"{meta.ActorLabel} on {connection.Name} ({meta.Environment}, Aronia {meta.Version})\nscopes: {string.Join(", ", meta.Scopes)}{(meta.Actor.Agent ? "\nagent: writes go to its per-client changeset" : "")}");
        });
        return command;
    }

    private static Command Token(CliContext context, Func<CliOutput> output)
    {
        var name = new Argument<string>("name") { Description = "What the token is for (shown in lists and the audit)." };
        var scopes = new Option<string[]>("--scope") { Description = "A scope (repeat it): content:read, content:write, content:publish, content:delete, schema:apply, admin, statistics:collect, forms:submit, forms:read (also lets the token mark and delete submissions and change recipients). Default: your token's.", HelpName = "scope", AllowMultipleArgumentsPerToken = true };
        var agent = new Option<bool>("--agent") { Description = "An agent's token: its untargeted writes go to its per-client changeset." };
        var client = new Option<string?>("--client") { Description = "The client name the token signs in as.", HelpName = "name" };
        var expires = new Option<string?>("--expires") { Description = "When it expires (ISO 8601; default 90 days).", HelpName = "time" };
        var create = new Command("create", "Create a personal access token (tokens.create). The secret is shown once.") { name, scopes, agent, client, expires };
        var write = Common.WriteOptions.Add(create);
        Verb.Connected(create, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["name"] = parse.GetValue(name) };
            if (parse.GetValue(scopes) is { Length: > 0 } list)
            {
                input["scopes"] = new JsonArray([.. list.Select(s => (JsonNode)s)]);
            }
            if (parse.GetValue(agent))
            {
                input["agent"] = true;
            }
            ContentCommands.Put(input, "client", parse.GetValue(client));
            ContentCommands.Put(input, "expiresAt", parse.GetValue(expires));
            var result = await Exec.RunAsync(connection, "tokens.create", input, write.From(parse), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data, text: Exec.Secret(result.Data) is { } secret ? $"{secret}\n(shown once: store it now)" : Exec.SecretShown);
        });

        var all = new Option<bool>("--all") { Description = "Everyone's tokens (needs tokens.manage)." };
        var list = new Command("ls", "List your tokens (tokens.list). Secrets are never shown.") { all };
        Verb.Connected(list, context, output, async (parse, connection, ct) =>
        {
            var result = await Exec.RunAsync(connection, "tokens.list", parse.GetValue(all) ? new JsonObject { ["all"] = true } : [], new ExecOptions(), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data);
        });

        var id = new Argument<string>("id") { Description = "The token's id." };
        var revoke = new Command("revoke", "Revoke a token (tokens.revoke).") { id };
        var revokeWrite = Common.WriteOptions.Add(revoke);
        Verb.Connected(revoke, context, output, async (parse, connection, ct) =>
        {
            var result = await Exec.RunAsync(connection, "tokens.revoke", new JsonObject { ["token"] = parse.GetValue(id) }, revokeWrite.From(parse), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data);
        });

        return new Command("token", "Personal access tokens.") { create, list, revoke };
    }

    private static Command Connections(CliContext context, Func<CliOutput> output)
    {
        static string Line(JsonNode? c) =>
            $"{c?["id"]}  {c?["client"],-40} {c?["kind"],-8} {string.Join(" ", c?["scopes"]?.AsArray().Select(s => (string?)s) ?? []),-30} " +
            $"{(c?["revokedAt"] is JsonNode revoked ? $"revoked {revoked}" : $"until {c?["expiresAt"]}")}{(c?["lastUsedAt"] is JsonNode used ? $", last used {used}" : "")}";

        var all = new Option<bool>("--all") { Description = "Everyone's connections (needs tokens.manage)." };
        var ended = new Option<bool>("--ended") { Description = "Revoked and expired connections too." };
        var limit = new Option<int?>("--limit") { Description = "At most this many (default 50).", HelpName = "n" };
        var after = new Option<string?>("--after") { Description = "The next page: the 'next' of the previous one.", HelpName = "id" };
        var list = new Command("ls", "List your connections: the apps (MCP hosts, this CLI's sign-ins) you consented to, their scopes and last use (connections.list).") { all, ended, limit, after };
        Verb.Connected(list, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject();
            if (parse.GetValue(all))
            {
                input["all"] = true;
            }
            if (parse.GetValue(ended))
            {
                input["ended"] = true;
            }
            if (parse.GetValue(limit) is { } n)
            {
                input["limit"] = n;
            }
            ContentCommands.Put(input, "after", parse.GetValue(after));
            var data = (await Exec.RunAsync(connection, "connections.list", input, new ExecOptions(), ct).ConfigureAwait(false)).Data;
            var lines = (data?["items"]?.AsArray() ?? []).Select(Line).ToList();
            if (data?["next"] is JsonNode next)
            {
                lines.Add($"(more: --after {next})");
            }
            return Exec.Print(output(), data, text: lines.Count == 0 ? "No connections." : string.Join("\n", lines));
        });

        var id = new Argument<string>("id") { Description = "The connection's id (aronia connections ls)." };
        var revoke = new Command("revoke", "Revoke a connection (connections.revoke): its tokens, and the tokens made with them, stop working, and the app asks for consent again next time.") { id };
        var write = Common.WriteOptions.Add(revoke);
        Verb.Connected(revoke, context, output, async (parse, connection, ct) =>
        {
            var result = await Exec.RunAsync(connection, "connections.revoke", new JsonObject { ["connection"] = parse.GetValue(id) }, write.From(parse), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data, text: Line(result.Data));
        });

        return new Command("connections", "Connections: the apps you signed in to this Aronia with (MCP hosts, the CLI). List and revoke them.") { list, revoke };
    }

    private static Command Clients(CliContext context, Func<CliOutput> output)
    {
        static string Line(JsonNode? c) =>
            $"{c?["id"],-28} {c?["kind"],-8} {c?["name"],-30} " +
            ((string?)c?["kind"] == "service"
                ? $"roles {string.Join(",", c?["roles"]?.AsArray().Select(r => (string?)r) ?? [])}, scopes {string.Join(" ", c?["scopes"]?.AsArray().Select(s => (string?)s) ?? [])}"
                : string.Join(" ", c?["redirectUris"]?.AsArray().Select(u => (string?)u) ?? []));

        static string ClientSecret(JsonNode? data) =>
            Exec.Secret(data) is { } secret ? $"client_secret: {secret}\n(the secret is shown once: store it now)" : Exec.SecretShown;

        var kind = new Option<string?>("--kind") { Description = "dynamic (MCP hosts that registered themselves) or service (CI and services).", HelpName = "kind" };
        var list = new Command("ls", "List the registered OAuth clients (clients.list; needs tokens.manage).") { kind };
        Verb.Connected(list, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject();
            ContentCommands.Put(input, "kind", parse.GetValue(kind));
            var data = (await Exec.RunAsync(connection, "clients.list", input, new ExecOptions(), ct).ConfigureAwait(false)).Data;
            var lines = (data?["items"]?.AsArray() ?? []).Select(Line).ToList();
            return Exec.Print(output(), data, text: lines.Count == 0 ? "No registered clients." : string.Join("\n", lines));
        });

        var name = new Argument<string>("name") { Description = "What the client is (shown in the audit and as its changesets' client)." };
        var roles = new Option<string[]>("--role") { Description = "A role its tokens act with (repeat it): aronia roles lists them.", HelpName = "role", AllowMultipleArgumentsPerToken = true, Required = true };
        var scopes = new Option<string[]>("--scope") { Description = "A scope its tokens may carry (repeat it). Default content:read and content:write.", HelpName = "scope", AllowMultipleArgumentsPerToken = true };
        var create = new Command("create", "Register a service client for CI or a service (clients.create): it gets tokens with the client credentials grant. The secret is shown once.") { name, roles, scopes };
        var createWrite = Common.WriteOptions.Add(create);
        Verb.Connected(create, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["name"] = parse.GetValue(name), ["roles"] = new JsonArray([.. (parse.GetValue(roles) ?? []).Select(r => (JsonNode)r)]) };
            if (parse.GetValue(scopes) is { Length: > 0 } given)
            {
                input["scopes"] = new JsonArray([.. given.Select(s => (JsonNode)s)]);
            }
            var result = await Exec.RunAsync(connection, "clients.create", input, createWrite.From(parse), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data, text: result.DryRun ? Line(result.Data?["client"])
                : $"client_id:     {result.Data?["client"]?["id"]}\n" + ClientSecret(result.Data));
        });

        Command Change(string verb, string operation, string description, bool secret)
        {
            var client = new Argument<string>("client") { Description = "The client's id." };
            var command = new Command(verb, description) { client };
            var write = Common.WriteOptions.Add(command);
            Verb.Connected(command, context, output, async (parse, connection, ct) =>
            {
                var result = await Exec.RunAsync(connection, operation, new JsonObject { ["client"] = parse.GetValue(client) }, write.From(parse), ct).ConfigureAwait(false);
                return Exec.Print(output(), result.Data, text: secret && !result.DryRun
                    ? ClientSecret(result.Data)
                    : Line(secret ? result.Data?["client"] : result.Data));
            });
            return command;
        }

        return new Command("clients", "Registered OAuth clients: service clients for CI and services (client credentials), and MCP hosts that registered themselves.")
        {
            list, create,
            Change("rotate-secret", "clients.rotateSecret", "Give a service client a new secret (clients.rotateSecret): the old one, and the tokens issued with it, stop working at once.", true),
            Change("delete", "clients.delete", "Remove a registered client (clients.delete): its tokens (or, for a registered MCP host, its connections) are revoked.", false),
        };
    }

    private static Command Users(CliContext context, Func<CliOutput> output)
    {
        static string Line(JsonNode? user) =>
            $"{user?["id"],-32} {user?["state"],-9} {string.Join(",", user?["roles"]?.AsArray().Select(r => r?["limits"] is null ? (string?)r?["role"] : $"{r?["role"]}(limited)").Distinct() ?? []),-20} " +
            $"{(user?["signIn"]?["passkeys"] is JsonNode n && (int)n > 0 ? $"{(int)n} passkey(s) " : "")}{((bool?)user?["signIn"]?["password"] == true ? "password " : "")}" +
            $"{string.Join(" ", user?["signIn"]?["providers"]?.AsArray().Select(p => (string?)p) ?? [])}".TrimEnd();

        var limit = new Option<int?>("--limit") { Description = "At most this many (default 50).", HelpName = "n" };
        var after = new Option<string?>("--after") { Description = "The next page: the 'next' of the previous one.", HelpName = "user" };
        var list = new Command("ls", "List the users: state (invited, active, disabled), roles and how they sign in (users.list; needs users.manage).") { limit, after };
        Verb.Connected(list, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject();
            if (parse.GetValue(limit) is { } n)
            {
                input["limit"] = n;
            }
            ContentCommands.Put(input, "after", parse.GetValue(after));
            var data = (await Exec.RunAsync(connection, "users.list", input, new ExecOptions(), ct).ConfigureAwait(false)).Data;
            var lines = (data?["items"]?.AsArray() ?? []).Select(Line).ToList();
            if (data?["next"] is JsonNode next)
            {
                lines.Add($"(more: --after {next})");
            }
            return Exec.Print(output(), data, text: lines.Count == 0 ? "No users." : string.Join("\n", lines));
        });

        var showUser = new Argument<string>("user") { Description = "The user's id (their email, or an identity provider's subject)." };
        var show = new Command("show", "A user: state, roles and where each comes from, sign-in methods and times (users.get).") { showUser };
        Verb.Connected(show, context, output, async (parse, connection, ct) =>
            Exec.Print(output(), (await Exec.RunAsync(connection, "users.get", new JsonObject { ["user"] = parse.GetValue(showUser) }, new ExecOptions(), ct).ConfigureAwait(false)).Data));

        var email = new Argument<string>("email") { Description = "Who to invite." };
        var name = new Option<string?>("--name") { Description = "Their name.", HelpName = "name" };
        var inviteRoles = new Option<string[]>("--role") { Description = "A role to grant them (repeat it; needs roles.manage): aronia roles lists them.", HelpName = "role", AllowMultipleArgumentsPerToken = true };
        var inviteGrants = GrantOption();
        var (inviteLink, inviteOpen) = LinkOptions();
        var invite = new Command("invite", "Invite someone by email (users.invite): they get a single-use link to register a passkey, valid for 7 days. Inviting an invited user again sends a new link. " +
            "Without an email sender, --link prints the link instead (valid for 24 hours) for you to pass on, and --open opens it in your browser (to set up your own passkey); both are for a person, and are confirmed first.")
        {
            email, name, inviteRoles, inviteGrants, inviteLink, inviteOpen,
        };
        var inviteWrite = Common.WriteOptions.Add(invite);
        Verb.Connected(invite, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["email"] = parse.GetValue(email) };
            ContentCommands.Put(input, "name", parse.GetValue(name));
            if (parse.GetValue(inviteRoles) is { Length: > 0 } roles)
            {
                input["roles"] = new JsonArray([.. roles.Select(r => (JsonNode)r)]);
            }
            if (parse.GetValue(inviteGrants) is { Length: > 0 } inviteGrantValues)
            {
                input["grants"] = Grants(inviteGrantValues);
            }
            var handed = parse.GetValue(inviteLink) || parse.GetValue(inviteOpen);
            if (handed)
            {
                input["delivery"] = "link";
            }
            var result = await Exec.RunAsync(connection, "users.invite", input, inviteWrite.From(parse), ct).ConfigureAwait(false);
            if (handed)
            {
                return HandedLink(connection, result, parse.GetValue(inviteOpen), $"An invitation for {result.Data?["user"]?["id"]}");
            }
            return Exec.Print(output(), result.Data, text: result.Data?["expiresAt"] is JsonNode until
                ? $"Invited {result.Data?["sentTo"]}: the link works until {until}."
                : $"Invited {result.Data?["sentTo"]}{(result.DryRun ? " (dry run)" : "")}.");
        });

        var recoverUser = new Argument<string>("user") { Description = "The user (their email), or an address granted roles in configuration that has no user yet." };
        var (recoverLink, recoverOpen) = LinkOptions();
        var recover = new Command("recover", "Make a recovery link for someone who can't sign in (users.recover; you need every permission they hold): opening it registers a new passkey. " +
            "It goes to their email (valid for an hour); --link prints it instead (valid for 24 hours) for you to pass on, and --open opens it in your browser. " +
            "For the first administrator on a host without email, run the host's recovery-link command on the server instead.")
        {
            recoverUser, recoverLink, recoverOpen,
        };
        var recoverWrite = Common.WriteOptions.Add(recover);
        Verb.Connected(recover, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["user"] = parse.GetValue(recoverUser) };
            var handed = parse.GetValue(recoverLink) || parse.GetValue(recoverOpen);
            if (handed)
            {
                input["delivery"] = "link";
            }
            var result = await Exec.RunAsync(connection, "users.recover", input, recoverWrite.From(parse), ct).ConfigureAwait(false);
            if (handed)
            {
                return HandedLink(connection, result, parse.GetValue(recoverOpen), $"A recovery link for {result.Data?["user"]?["id"]}");
            }
            return Exec.Print(output(), result.Data, text: $"Sent a recovery link to {result.Data?["sentTo"]}{(result.DryRun ? " (dry run)" : $": it works until {result.Data?["expiresAt"]}")}.");
        });

        static Option<string[]> GrantOption() => new("--grant")
        {
            Description = "A role granted within limits (repeat it): role,site=main,subtree=<page id>,types=article|tag,locales=en|nb,own. " +
                "Limits combine: the grant covers entries that meet all of them (own: entries they created). You can only give a grant you hold yourself with limits no narrower.",
            HelpName = "grant",
        };

        // A --grant value in the input's shape: the role first, then key=value limits; lists are separated by '|'.
        static JsonArray Grants(string[] values)
        {
            var grants = new JsonArray();
            foreach (var value in values)
            {
                var parts = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0 || parts[0].Contains('='))
                {
                    throw BadGrant(value, "it starts with the role");
                }
                var grant = new JsonObject { ["role"] = parts[0] };
                foreach (var part in parts.Skip(1))
                {
                    var at = part.IndexOf('=');
                    var key = at < 0 ? part : part[..at];
                    var given = at < 0 ? null : part[(at + 1)..];
                    switch (key)
                    {
                        case "site" or "subtree" when !string.IsNullOrEmpty(given):
                            grant[key] = given;
                            break;
                        case "types" or "locales" when !string.IsNullOrEmpty(given):
                            grant[key] = new JsonArray([.. given.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(v => (JsonNode)v)]);
                            break;
                        case "own" when given is null or "true":
                            grant["ownOnly"] = true;
                            break;
                        default:
                            throw BadGrant(value, $"'{part}' is not a limit");
                    }
                }
                grants.Add((JsonNode)grant);
            }
            return grants;
        }

        static CliProblemException BadGrant(string value, string why) => new(new CliProblem("usage", "badInput",
            $"The grant '{value}' can't be read: {why}.",
            Hint: "Write it as role,site=main,subtree=<page id>,types=article|tag,locales=en|nb,own (every limit is optional)."));

        static (Option<bool> Link, Option<bool> Open) LinkOptions() =>
        (
            new Option<bool>("--link") { Description = "Print the link instead of emailing it (shown once, valid for 24 hours): pass it on yourself, over a channel you trust." },
            new Option<bool>("--open") { Description = "Open the link in your browser instead of emailing it: for setting up your own passkey." }
        );

        // A link handed back: printed (in JSON too: it is the result), or opened in the browser and left out of the output.
        int HandedLink(Connection connection, CallResult result, bool open, string what)
        {
            if (result.DryRun || result.Data?["link"] is not JsonNode linkNode)
            {
                return Exec.Print(output(), result.Data, text: result.DryRun ? $"{what} would be made (dry run): no link yet." : $"{what} was made, but the answer carries no link (a repeated call shows it only once).");
            }
            if (HostAddresses.Link(connection.BaseUrl, (string?)linkNode) is not { } link)
            {
                var withheld = result.Data!.DeepClone().AsObject();
                withheld["link"] = null;
                return Exec.Print(output(), withheld, text: $"{what} was made, but the link in the answer isn't a web address, so it isn't opened or printed.");
            }
            var until = result.Data?["expiresAt"];
            if (open && context.OpenBrowser(link))
            {
                var data = result.Data!.DeepClone().AsObject();
                data["link"] = null;
                data["opened"] = true;
                return Exec.Print(output(), data, text: $"{what} opened in your browser: register your passkey there (the link works once, until {until}).");
            }
            return Exec.Print(output(), result.Data, text: $"{what} (works once, until {until}; anyone who opens it signs in as them, so pass it on over a channel you trust):\n{link}");
        }

        var rolesUser = new Argument<string>("user") { Description = "The user." };
        var roleNames = new Argument<string[]>("role") { Description = "The roles to assign (none clears the assigned ones).", Arity = ArgumentArity.ZeroOrMore };
        var setGrants = GrantOption();
        var setRoles = new Command("set-roles", "Set the roles assigned to a user (users.setRoles; needs roles.manage): the roles given hold everywhere, each --grant only within its limits, and together they replace the assigned ones. Roles from configuration and identity providers stay.") { rolesUser, roleNames, setGrants };
        var setRolesWrite = Common.WriteOptions.Add(setRoles);
        Verb.Connected(setRoles, context, output, async (parse, connection, ct) =>
        {
            var input = new JsonObject { ["user"] = parse.GetValue(rolesUser), ["roles"] = new JsonArray([.. (parse.GetValue(roleNames) ?? []).Select(r => (JsonNode)r)]) };
            if (parse.GetValue(setGrants) is { Length: > 0 } grantValues)
            {
                input["grants"] = Grants(grantValues);
            }
            var result = await Exec.RunAsync(connection, "users.setRoles", input, setRolesWrite.From(parse), ct).ConfigureAwait(false);
            return Exec.Print(output(), result.Data, text: Line(result.Data));
        });

        Command Change(string verb, string operation, string description)
        {
            var user = new Argument<string>("user") { Description = "The user." };
            var command = new Command(verb, description) { user };
            var write = Common.WriteOptions.Add(command);
            Verb.Connected(command, context, output, async (parse, connection, ct) =>
            {
                var result = await Exec.RunAsync(connection, operation, new JsonObject { ["user"] = parse.GetValue(user) }, write.From(parse), ct).ConfigureAwait(false);
                return Exec.Print(output(), result.Data);
            });
            return command;
        }

        return new Command("users", "Users: list them, show one, invite, make a recovery link, set roles, disable, enable or delete (needs users.manage; aronia login --admin for a browser sign-in).")
        {
            list, show, invite, recover, setRoles,
            Change("disable", "users.disable", "Disable a user (users.disable): they sign in nowhere, and their tokens, connections and sessions are revoked at once."),
            Change("enable", "users.enable", "Enable a disabled user (users.enable)."),
            Change("delete", "users.delete", "Delete a user (users.delete): their sign-in methods, grants, tokens and connections go, and their events keep a pseudonymous id. It can't be undone, so it is confirmed first."),
        };
    }

    private static Command Roles(CliContext context, Func<CliOutput> output)
    {
        var command = new Command("roles", "List the roles and their permissions (roles.list): the built-in ones and those in Aronia:Access:Roles. Grant them with aronia users set-roles.");
        Verb.Connected(command, context, output, async (parse, connection, ct) =>
        {
            var data = (await Exec.RunAsync(connection, "roles.list", [], new ExecOptions(), ct).ConfigureAwait(false)).Data;
            var lines = (data?["items"]?.AsArray() ?? []).Select(r => $"{r?["name"],-12} {string.Join(", ", r?["permissions"]?.AsArray().Select(p => (string?)p) ?? [])}{((string?)r?["source"] == "configuration" ? "  (configuration)" : "")}");
            return Exec.Print(output(), data, text: string.Join("\n", lines));
        });
        return command;
    }
}
