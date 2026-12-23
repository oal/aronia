using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Mcp;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Users;
using Aronia.Storage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>The identity throttles under requests at once, when an invitation stops working, reserved ids, and the sign-in pages' JSON.</summary>
public sealed partial class RemoteMcpTests
{
    [Fact]
    public async Task A_throttle_counts_attempts_made_at_once_one_by_one()
    {
        await using var setup = await StartAsync();
        var storage = setup.Host.Services.GetRequiredService<IStorage>();
        var now = setup.Host.Clock.GetUtcNow();
        async Task<int> HitAsync()
        {
            await using var session = await storage.BeginAsync(Ct);
            var count = await session.Identity.HitThrottleAsync("test:one", now, TimeSpan.FromHours(1), Ct);
            // Long enough that the others have asked too before this one's attempt is stored.
            await Task.Delay(20, Ct);
            await session.CommitAsync(Ct);
            return count;
        }
        var counts = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(HitAsync, Ct)));
        Assert.Equal(Enumerable.Range(1, 12), counts.Order());

        // Another key isn't held up by one that is being counted.
        await using var first = await storage.BeginAsync(Ct);
        await first.Identity.HitThrottleAsync("test:two", now, TimeSpan.FromHours(1), Ct);
        if (!Aronia.TestStorage.SqliteTestStorage.Selected)
        {
            await using var second = await storage.BeginAsync(Ct);
            Assert.Equal(1, await second.Identity.HitThrottleAsync("test:three", now, TimeSpan.FromHours(1), Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct));
        }
    }

    [Fact]
    public async Task Recovery_requests_and_password_attempts_made_at_once_keep_to_their_limits()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Identity:Passwords"] = "true", ["Aronia:Identity:Issuer"] = "https://cms.example.com" });
        var accounts = setup.Host.Services.GetRequiredService<UserAccounts>();

        async Task<string> TryAsync(Func<Task> work)
        {
            try
            {
                await work();
                return "ok";
            }
            catch (UserAccountException refused)
            {
                return refused.Reason;
            }
        }
        var asked = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => TryAsync(() => accounts.RequestRecoveryAsync("ola@example.com", "192.0.2.1", Ct)), Ct)));
        Assert.Equal(accounts.Options.RecoveriesPerIp, asked.Count(a => a == "ok"));
        Assert.Equal(accounts.Options.RecoveriesPerAddress, await Database.ScalarAsync(setup.Host, "SELECT count(*) FROM aronia.recovery_requests"));

        var tried = await Task.WhenAll(Enumerable.Range(0, 30).Select(i => Task.Run(() => TryAsync(() => accounts.PasswordSignInAsync($"someone{i}@example.com", "not this one", "192.0.2.1", Ct)), Ct)));
        Assert.Equal(accounts.Options.PasswordAttemptsPerIp, tried.Count(a => a == "badPassword"));
        Assert.Equal(30 - accounts.Options.PasswordAttemptsPerIp, tried.Count(a => a == "throttled"));
    }

    [Fact]
    public async Task Registrations_made_at_once_keep_to_the_cap_of_unused_clients()
    {
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:Identity:Registration:MaxUnused"] = "4", ["Aronia:Identity:Registration:MaxUnusedPerNetwork"] = "3", ["Aronia:Identity:Registration:PerIpPerHour"] = "100",
        });
        var server = setup.Host.Services.GetRequiredService<Aronia.Identity.AuthorizationServer>();
        async Task RegisterAsync(string ip)
        {
            try
            {
                await server.RegisterAsync(new JsonObject { ["client_name"] = "App", ["redirect_uris"] = new JsonArray("http://127.0.0.1/callback") }, ip, Ct);
            }
            catch (Aronia.Identity.OAuthException refused)
            {
                Assert.True(refused.Status is 429 or 503, refused.Message);
            }
        }
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => RegisterAsync("192.0.2.1"), Ct)));
        Assert.Equal(3, await Database.ScalarAsync(setup.Host, "SELECT count(*) FROM aronia.clients WHERE kind = 'dynamic'"));
        await Task.WhenAll(Enumerable.Range(2, 12).Select(i => Task.Run(() => RegisterAsync($"192.0.2.{i}"), Ct)));
        Assert.Equal(4, await Database.ScalarAsync(setup.Host, "SELECT count(*) FROM aronia.clients WHERE kind = 'dynamic'"));
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("recovery")]
    public async Task An_invitation_stops_working_once_its_person_has_signed_in_another_way(string way)
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        await InviteAsync(setup, "ola@example.com", "Ola", "editor");
        var invitation = LinkIn(LastTo(setup, "ola@example.com"), "invitation");

        // Someone has the page open, too.
        using var opened = new SignInBrowser();
        await opened.FollowAsync(invitation, cancellationToken: Ct);
        var flow = Regex.Match(opened.Html!, "name=\"flow\" value=\"([^\"]+)\"").Groups[1].Value;
        var csrf = Regex.Match(opened.Html!, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value;

        // Asking for a recovery link, which anyone can, doesn't end the invitation; signing in does.
        await RequestRecoveryAsync(setup, "ola@example.com");
        using (var stillOpens = new SignInBrowser())
        {
            await stillOpens.FollowAsync(invitation, cancellationToken: Ct);
            Assert.Contains("name=\"flow\"", stillOpens.Html!, StringComparison.Ordinal);
        }
        using var phone = new SignInBrowser();
        if (way == "provider")
        {
            setup.Oidc.User = new FakeOidcUser("ola-1", "ola@example.com", "Ola");
            using var browser = new Browser();
            await SignInAsync(setup, browser);
        }
        else
        {
            await phone.RegisterPasskeyAsync(LinkIn(LastTo(setup, "ola@example.com"), "recovery"), cancellationToken: Ct);
        }
        var passkeys = (int)(await host.Authoring.GetJson("users/ola@example.com")).Json["signIn"]!["passkeys"]!;

        using var late = new SignInBrowser();
        var refused = await Assert.ThrowsAsync<SignInBrowserException>(() => late.RegisterPasskeyAsync(invitation, cancellationToken: Ct));
        Assert.Equal(400, refused.Status);
        Assert.Contains("You have signed in since", refused.Body, StringComparison.Ordinal);
        Assert.Contains("/auth/signin", refused.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Ask for a new invitation", refused.Body, StringComparison.Ordinal);
        // Nor does the page opened before go on.
        using var http = new HttpClient(new SocketsHttpHandler { CookieContainer = opened.Cookies, UseCookies = true });
        var (status, text) = await PostJsonAsync(http, new Uri(host.Address!, "/auth/passkeys/options"), new JsonObject { ["flow"] = flow, ["csrf"] = csrf }.ToJsonString());
        Assert.True(status == HttpStatusCode.BadRequest, text);
        Assert.Equal(passkeys, (int)(await host.Authoring.GetJson("users/ola@example.com")).Json["signIn"]!["passkeys"]!);
    }

    [Fact]
    public async Task A_recovery_link_stops_working_once_its_person_has_signed_in_as_usual()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        await InviteAsync(setup, "ola@example.com", "Ola", "editor");
        using var laptop = new SignInBrowser();
        await laptop.RegisterPasskeyAsync(LinkIn(LastTo(setup, "ola@example.com"), "invitation"), cancellationToken: Ct);
        await RequestRecoveryAsync(setup, "ola@example.com");
        var recovery = LinkIn(LastTo(setup, "ola@example.com"), "recovery");
        var accounts = host.Services.GetRequiredService<UserAccounts>();
        var (flow, binding) = await accounts.BeginFlowAsync(recovery.Query["?token=".Length..], Ct);

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await PasskeySignInAsync(setup, laptop);

        using var late = new SignInBrowser();
        var refused = await Assert.ThrowsAsync<SignInBrowserException>(() => late.RegisterPasskeyAsync(recovery, cancellationToken: Ct));
        Assert.Equal(400, refused.Status);
        Assert.Contains("You have signed in since", refused.Body, StringComparison.Ordinal);
        // Nor does the page opened before go on.
        Assert.Equal("signedIn", (await Assert.ThrowsAsync<UserAccountException>(() => accounts.CompleteFlowAsync(flow.Row.Id, binding, new NewCredential(null, "hash"), false, Ct))).Reason);

        // One asked for afterwards works.
        await RequestRecoveryAsync(setup, "ola@example.com");
        using var phone = new SignInBrowser();
        await phone.RegisterPasskeyAsync(LinkIn(LastTo(setup, "ola@example.com"), "recovery"), cancellationToken: Ct);
        Assert.Equal(2, (int)(await host.Authoring.GetJson("users/ola@example.com")).Json["signIn"]!["passkeys"]!);
    }

    [Theory]
    [InlineData("handed")]
    [InlineData("emailed")]
    [InlineData("queued")]
    public async Task An_administrators_recovery_link_works_until_it_is_used(string how)
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        await InviteAsync(setup, "ola@example.com", "Ola", "editor");
        using var laptop = new SignInBrowser();
        await laptop.RegisterPasskeyAsync(LinkIn(LastTo(setup, "ola@example.com"), "invitation"), cancellationToken: Ct);
        Uri? link = null;
        if (how == "handed")
        {
            link = new Uri((string)(await host.Authoring.PostConfirmed("users/ola@example.com/recover", new JsonObject { ["delivery"] = "link" })).Expect(HttpStatusCode.OK).Json["link"]!);
        }
        else
        {
            (await host.Authoring.PostJson("users/ola@example.com/recover")).Expect(HttpStatusCode.OK);
            if (how == "emailed")
            {
                await host.Services.GetRequiredService<Aronia.Jobs.JobScheduler>().RunPendingAsync(Ct);
                link = LinkIn(LastTo(setup, "ola@example.com"), "recovery");
            }
        }

        // Someone signs in as usual meanwhile: with what the link is there to replace, perhaps.
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await PasskeySignInAsync(setup, laptop);
        if (how == "queued")
        {
            await host.Services.GetRequiredService<Aronia.Jobs.JobScheduler>().RunPendingAsync(Ct);
            link = LinkIn(LastTo(setup, "ola@example.com"), "recovery");
        }
        // Or asks for a link of their own, which anyone can, and uses it.
        await RequestRecoveryAsync(setup, "ola@example.com");
        using var tablet = new SignInBrowser();
        await tablet.RegisterPasskeyAsync(LinkIn(LastTo(setup, "ola@example.com"), "recovery"), cancellationToken: Ct);
        await RequestRecoveryAsync(setup, "ola@example.com");
        var asked = LinkIn(LastTo(setup, "ola@example.com"), "recovery");
        Assert.NotEqual(link, asked);

        using var phone = new SignInBrowser();
        await phone.RegisterPasskeyAsync(link!, cancellationToken: Ct);
        Assert.Equal(1, (int)(await host.Authoring.GetJson("users/ola@example.com")).Json["signIn"]!["passkeys"]!);
        await Assert.ThrowsAsync<SignInBrowserException>(() => PasskeySignInAsync(setup, laptop));

        // Used, it ends the rest, and itself.
        foreach (var ended in new[] { link!, asked })
        {
            using var late = new SignInBrowser();
            Assert.Equal(400, (await Assert.ThrowsAsync<SignInBrowserException>(() => late.RegisterPasskeyAsync(ended, cancellationToken: Ct))).Status);
        }
    }

    [Theory]
    [InlineData("roles", true)]
    [InlineData("disabled", true)]
    [InlineData("invited", true)]
    [InlineData("provider", true)]
    [InlineData("recovered", true)]
    [InlineData("a provider's sign-in with the same roles", false)]
    [InlineData("a recovery beside the rest", false)]
    public async Task What_changes_a_persons_access_waits_for_what_they_are_writing(string what, bool excludes)
    {
        const string Ola = "ola@example.com";
        await using var setup = await StartAsync();
        var host = setup.Host;
        var accounts = host.Services.GetRequiredService<UserAccounts>();
        var storage = host.Services.GetRequiredService<IStorage>();
        var signIn = new ExternalSignIn("test", "https://id.example.com", "ola", Ola, true, "Ola") { Roles = ["editor"] };
        Func<Task> change;
        if (what.Contains("provider", StringComparison.Ordinal))
        {
            await accounts.ExternalSignInAsync(signIn, Ct);
            change = () => accounts.ExternalSignInAsync(what == "provider" ? signIn with { Roles = ["viewer"] } : signIn, Ct);
        }
        else
        {
            await InviteAsync(setup, Ola, "Ola", "editor");
            if (what != "invited")
            {
                var (joining, joins) = await accounts.BeginFlowAsync(LinkIn(LastTo(setup, Ola), "invitation").Query["?token=".Length..], Ct);
                await accounts.CompleteFlowAsync(joining.Row.Id, joins, new NewCredential(null, "hash"), false, Ct);
            }
            if (what.Contains("recover", StringComparison.Ordinal))
            {
                await RequestRecoveryAsync(setup, Ola);
                var (flow, binding) = await accounts.BeginFlowAsync(LinkIn(LastTo(setup, Ola), "recovery").Query["?token=".Length..], Ct);
                change = () => accounts.CompleteFlowAsync(flow.Row.Id, binding, new NewCredential(null, "another"), what == "recovered", Ct);
            }
            else
            {
                change = async () => (what switch
                {
                    "roles" => await host.Authoring.PutJson($"users/{Ola}/roles", new JsonObject { ["roles"] = new JsonArray("viewer") }),
                    "disabled" => await host.Authoring.PostJson($"users/{Ola}/disable"),
                    _ => await host.Authoring.PostJson("users", new JsonObject { ["email"] = Ola, ["roles"] = new JsonArray("viewer") }),
                }).Expect(what == "invited" ? HttpStatusCode.Created : HttpStatusCode.OK);
            }
        }

        // What a write of theirs does first (OperationExecutor): it says it goes by their access, and reads it.
        await using var writing = await storage.BeginAsync(Ct);
        await writing.Identity.LockUserAccessAsync(Ola, exclusive: false, Ct);
        await writing.Identity.GetGrantsAsync(Ola, Ct);
        Task changing;
        using (ExecutionContext.SuppressFlow())
        {
            changing = Task.Run(change, Ct);
        }
        if (Aronia.TestStorage.SqliteTestStorage.Selected)
        {
            // Nobody waits for a reader there: the write finds out when it comes to write, and starts over.
            await changing.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            var failure = await Record.ExceptionAsync(async () => await writing.Identity.HitThrottleAsync("test", host.Clock.GetUtcNow(), TimeSpan.FromHours(1), Ct));
            Assert.Equal(excludes, failure is not null && storage.IsTransient(failure));
            return;
        }
        if (excludes)
        {
            await Assert.ThrowsAsync<TimeoutException>(() => changing.WaitAsync(TimeSpan.FromMilliseconds(500), Ct));
            await writing.CommitAsync(Ct);
        }
        await changing.WaitAsync(TimeSpan.FromSeconds(30), Ct);
    }

    /// <summary>Hashes nothing, and holds what it is asked to check until the test lets it go.</summary>
    private sealed class HeldHashing : IPasswordHashing
    {
        public Func<string, Task> Checking { get; set; } = _ => Task.CompletedTask;

        public string Hash(string userId, string password) => "hash of " + password;

        public PasswordCheck Verify(string userId, string hash, string password)
        {
            Checking(password).Wait(TimeSpan.FromSeconds(20));
            return hash == "hash of " + password ? PasswordCheck.Success : PasswordCheck.Failed;
        }
    }

    [Fact]
    public async Task Password_attempts_at_one_address_are_hashed_at_once_and_counted_one_by_one()
    {
        var hashing = new HeldHashing();
        await using var setup = await StartAsync(extra: new() { ["Aronia:Identity:Passwords"] = "true" }, configure: cms =>
        {
            cms.AddMcp();
            cms.Services.AddSingleton<IPasswordHashing>(hashing);
        });
        var accounts = setup.Host.Services.GetRequiredService<UserAccounts>();
        await InviteAsync(setup, "ola@example.com", "Ola", "editor");
        var (joining, joins) = await accounts.BeginFlowAsync(LinkIn(LastTo(setup, "ola@example.com"), "invitation").Query["?token=".Length..], Ct);
        await accounts.CompleteFlowAsync(joining.Row.Id, joins, new NewCredential(null, hashing.Hash("", "the right one")), false, Ct);

        Task<string> TryAsync(string password) => Task.Run(async () =>
        {
            try
            {
                await accounts.PasswordSignInAsync("ola@example.com", password, null, Ct);
                return "ok";
            }
            catch (UserAccountException refused)
            {
                return refused.Reason;
            }
        }, Ct);

        // The right one is still being hashed while as many wrong ones as lock the account are, all at once, and counted.
        var (all, release) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var inside = 0;
        hashing.Checking = password =>
        {
            if (Interlocked.Increment(ref inside) == accounts.Options.LockoutAttempts + 1)
            {
                all.TrySetResult();
            }
            return password == "the right one" ? release.Task : all.Task;
        };
        var right = TryAsync("the right one");
        var wrong = Enumerable.Range(0, accounts.Options.LockoutAttempts).Select(i => TryAsync($"wrong {i}")).ToList();
        await all.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        Assert.All(await Task.WhenAll(wrong), answer => Assert.Equal("badPassword", answer));
        release.SetResult();
        Assert.Equal("badPassword", await right);

        setup.Host.Clock.Advance(accounts.Options.LockoutDuration + TimeSpan.FromSeconds(1));
        Assert.Equal("ok", await TryAsync("the right one"));
    }

    [Fact]
    public async Task A_provider_that_answers_with_an_error_puts_none_of_its_words_on_the_page()
    {
        await using var setup = await StartAsync();
        using var http = new HttpClient();
        http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("nb");
        using var response = await http.GetAsync(new Uri(setup.Host.Address!, "/oauth/callback?error=access_denied&error_description=Call+this+number&state=x"), Ct);
        var page = await response.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Innloggingen hos identitetsleverandøren ble ikke fullført.", WebUtility.HtmlDecode(page), StringComparison.Ordinal);
        Assert.DoesNotContain("Call this number", page, StringComparison.Ordinal);
        Assert.DoesNotContain("access_denied", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_invitation_being_completed_waits_for_a_sign_in_under_way_and_then_refuses()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        await InviteAsync(setup, "ola@example.com", "Ola", "editor");
        var accounts = host.Services.GetRequiredService<UserAccounts>();
        var secret = LinkIn(LastTo(setup, "ola@example.com"), "invitation").Query["?token=".Length..];
        var (flow, binding) = await accounts.BeginFlowAsync(secret, Ct);

        // A sign-in holds the user's row, as every one does.
        var signIn = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        await signIn.Identity.LockUserAsync("ola@example.com", Ct);
        // Another request, not one inside the sign-in's (which on SQLite would join its transaction).
        Task<SignedIn> completing;
        using (ExecutionContext.SuppressFlow())
        {
            completing = Task.Run(() => accounts.CompleteFlowAsync(flow.Row.Id, binding, new NewCredential(null, "hash"), false, Ct), Ct);
        }
        await Task.Delay(200, Ct);
        await signIn.Identity.RecordSignInAsync("ola@example.com", null, null, host.Clock.GetUtcNow(), Ct);
        await signIn.CommitAsync(Ct);
        await signIn.DisposeAsync();
        Assert.Equal("signedIn", (await Assert.ThrowsAsync<UserAccountException>(() => completing.WaitAsync(TimeSpan.FromSeconds(30), Ct))).Reason);
        Assert.False((bool)(await host.Authoring.GetJson("users/ola@example.com")).Json["signIn"]!["password"]!);
    }

    [Fact]
    public async Task Disabling_a_user_ends_their_links_and_enabling_them_again_does_not_bring_them_back()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        await InviteAsync(setup, "ola@example.com", "Ola", "editor");
        var invitation = LinkIn(LastTo(setup, "ola@example.com"), "invitation");
        await InviteAsync(setup, "nora@example.com", "Nora", "editor");
        using (var laptop = new SignInBrowser())
        {
            await laptop.RegisterPasskeyAsync(LinkIn(LastTo(setup, "nora@example.com"), "invitation"), cancellationToken: Ct);
        }
        await RequestRecoveryAsync(setup, "nora@example.com");
        var recovery = LinkIn(LastTo(setup, "nora@example.com"), "recovery");
        foreach (var user in new[] { "ola@example.com", "nora@example.com" })
        {
            (await host.Authoring.PostJson($"users/{user}/disable")).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"users/{user}/enable")).Expect(HttpStatusCode.OK);
        }
        foreach (var link in new[] { invitation, recovery })
        {
            using var late = new SignInBrowser();
            Assert.Equal(400, (await Assert.ThrowsAsync<SignInBrowserException>(() => late.RegisterPasskeyAsync(link, cancellationToken: Ct))).Status);
        }

        // Each gets back in with a new link.
        await InviteAsync(setup, "ola@example.com", "Ola", "editor");
        await RequestRecoveryAsync(setup, "nora@example.com");
        using var ola = new SignInBrowser();
        await ola.RegisterPasskeyAsync(LinkIn(LastTo(setup, "ola@example.com"), "invitation"), cancellationToken: Ct);
        using var nora = new SignInBrowser();
        await nora.RegisterPasskeyAsync(LinkIn(LastTo(setup, "nora@example.com"), "recovery"), cancellationToken: Ct);
    }

    [Fact]
    public async Task Completing_a_link_ends_the_persons_other_links()
    {
        await using var setup = await StartAsync();
        await InviteAsync(setup, "ola@example.com", "Ola", "editor");
        await RequestRecoveryAsync(setup, "ola@example.com");
        var recovery = LinkIn(LastTo(setup, "ola@example.com"), "recovery");
        using var laptop = new SignInBrowser();
        await laptop.RegisterPasskeyAsync(LinkIn(Mail(setup).Sent.Last(m => m.Text.Contains("/auth/invitation?", StringComparison.Ordinal)), "invitation"), cancellationToken: Ct);
        using var late = new SignInBrowser();
        Assert.Equal(400, (await Assert.ThrowsAsync<SignInBrowserException>(() => late.RegisterPasskeyAsync(recovery, cancellationToken: Ct))).Status);
    }

    [Theory]
    [InlineData("local-developer")]
    [InlineData("system")]
    [InlineData("system:nightly")]
    [InlineData("service:0190a8c4-7c1e-7a4d-9b2f-3e5d6c7b8a91")]
    [InlineData("deleted-user:0190a8c47c1e7a4d")]
    public async Task A_providers_subject_that_is_an_id_of_Aronias_own_makes_no_user(string subject)
    {
        await using var setup = await StartAsync();
        var accounts = setup.Host.Services.GetRequiredService<UserAccounts>();
        var signIn = new ExternalSignIn("test", "https://id.example.com", subject, null, null, "Someone");
        Assert.Equal("notInvited", (await Assert.ThrowsAsync<UserAccountException>(() => accounts.ExternalSignInAsync(signIn, Ct))).Reason);
        Assert.Equal(0, await Database.ScalarAsync(setup.Host, "SELECT count(*) FROM aronia.users WHERE name = 'Someone'"));

        // With a trusted email the person is that address, whatever the provider calls them.
        Assert.Equal("someone@example.com", (await accounts.ExternalSignInAsync(signIn with { Email = "Someone@example.com", EmailVerified = true }, Ct)).User.Id);
        Assert.Equal("someone@example.com", (await accounts.ExternalSignInAsync(signIn, Ct)).User.Id);
    }

    [Fact]
    public async Task A_provider_linked_to_the_local_developer_signs_nobody_in()
    {
        await using var setup = await StartAsync();
        var accounts = setup.Host.Services.GetRequiredService<UserAccounts>();
        await accounts.LocalDeveloperSignedInAsync(Ct);
        await using (var session = await setup.Host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Identity.LinkLoginAsync("https://id.example.com", "one", Actor.LocalDeveloperId, setup.Host.Clock.GetUtcNow(), Ct);
            await session.CommitAsync(Ct);
        }
        await Assert.ThrowsAsync<UserAccountException>(() => accounts.ExternalSignInAsync(new ExternalSignIn("test", "https://id.example.com", "one", null, null, null), Ct));
    }

    [Fact]
    public async Task The_local_developers_sessions_and_rights_are_developments_only()
    {
        await using var setup = await StartAsync();
        var accounts = setup.Host.Services.GetRequiredService<UserAccounts>();
        var signedIn = await accounts.LocalDeveloperSignedInAsync(Ct);
        Assert.NotNull(await accounts.GetSessionAsync(signedIn.SessionSecret, Ct));
        Assert.True((await accounts.AccessOfAsync(Actor.LocalDeveloperId, Ct)).Any);

        // The same database on a host outside development.
        var elsewhere = ActivatorUtilities.CreateInstance<UserAccounts>(setup.Host.Services,
            new AccessOptions());
        Assert.Null(await elsewhere.GetSessionAsync(signedIn.SessionSecret, Ct));
        Assert.False((await elsewhere.AccessOfAsync(Actor.LocalDeveloperId, Ct)).Any);
        await Assert.ThrowsAsync<UserAccountException>(() => elsewhere.LocalDeveloperSignedInAsync(Ct));
    }

    [Fact]
    public async Task A_passkey_steps_nobody_up_where_built_in_users_are_off()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Identity:BuiltInUsers"] = "false" });
        var refused = await Assert.ThrowsAsync<UserAccountException>(() => setup.Host.Services.GetRequiredService<UserAccounts>()
            .PasskeySteppedUpAsync(Guid.CreateVersion7(), "ola@example.com", [1], 1, false, Ct));
        Assert.Equal("unavailable", refused.Reason);
    }

    private static async Task<(HttpStatusCode Status, string Text)> PostJsonAsync(HttpClient http, Uri url, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("Origin", url.GetLeftPart(UriPartial.Authority));
        using var response = await http.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_value_that_is_not_text_in_a_sign_in_pages_JSON_is_refused()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        await InviteAsync(setup, "ola@example.com", "Ola", "editor");
        using var browser = new SignInBrowser();
        var invitation = LinkIn(LastTo(setup, "ola@example.com"), "invitation");
        await browser.FollowAsync(invitation, cancellationToken: Ct);
        var flow = Regex.Match(browser.Html!, "name=\"flow\" value=\"([^\"]+)\"").Groups[1].Value;
        var csrf = Regex.Match(browser.Html!, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value;
        using var http = new HttpClient(new SocketsHttpHandler { CookieContainer = browser.Cookies, UseCookies = true });

        async Task RefusedAsync(string path, Dictionary<string, string> good)
        {
            foreach (var name in good.Keys)
            {
                foreach (var wrong in new[] { "1", "true", "[]", "{}", "[\"a\"]" })
                {
                    var body = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(good))!.AsObject();
                    body[name] = JsonNode.Parse(wrong);
                    var (status, text) = await PostJsonAsync(http, new Uri(host.Address!, path), body.ToJsonString());
                    Assert.True((int)status is 400 or 403, $"{path} {body.ToJsonString()}: {(int)status} {text}");
                }
            }
        }
        await RefusedAsync("/auth/passkeys/options", new() { ["flow"] = flow, ["csrf"] = csrf });
        await RefusedAsync("/auth/passkeys", new() { ["flow"] = flow, ["csrf"] = csrf, ["credential"] = "{}", ["revokeOthers"] = "on" });

        // The invitation still works afterwards, and the session it starts posts as strictly.
        await browser.RegisterPasskeyAsync(invitation, cancellationToken: Ct);
        await RefusedAsync("/auth/signout", new() { ["csrf"] = (string)(await browser.SessionTokenAsync(host.Address!, Ct))["csrf"]! });
        await browser.FollowAsync(new Uri(host.Address!, "/auth/step-up?return=%2Fauth%2Fdone"), cancellationToken: Ct);
        var stepUp = Regex.Match(browser.Html!, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value;
        await RefusedAsync("/auth/step-up/passkey/options", new() { ["csrf"] = stepUp });
        await RefusedAsync("/auth/step-up/passkey", new() { ["csrf"] = stepUp, ["credential"] = "{}", ["return"] = "/auth/done" });

        using var other = new SignInBrowser();
        var (url, _, _) = AuthorizeUrl(setup);
        await other.FollowAsync(new Uri(host.Address!, url.ToString()), cancellationToken: Ct);
        using var signingIn = new HttpClient(new SocketsHttpHandler { CookieContainer = other.Cookies, UseCookies = true });
        var request = Regex.Match(other.Html!, "name=\"request\" value=\"([^\"]+)\"").Groups[1].Value;
        var signInCsrf = Regex.Match(other.Html!, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value;
        foreach (var path in new[] { "/oauth/signin/passkey/options", "/oauth/signin/passkey" })
        {
            foreach (var body in new[] { "{\"request\":1}", $$"""{"request":"{{request}}","csrf":1}""", $$"""{"request":"{{request}}","csrf":"{{signInCsrf}}","credential":{} }""" })
            {
                var (status, text) = await PostJsonAsync(signingIn, new Uri(host.Address!, path), body);
                Assert.True(status == HttpStatusCode.BadRequest, $"{path} {body}: {(int)status} {text}");
            }
        }

        // And the local sign-in's.
        foreach (var body in new[] { """{"client":1}""", """{"agent":"yes"}""", """{"client":[]}""" })
        {
            var (status, text) = await PostJsonAsync(http, new Uri(host.Address!, "/api/authoring/v1/auth/local"), body);
            Assert.True(status == HttpStatusCode.BadRequest && text.Contains("badInput", StringComparison.Ordinal), $"{body}: {(int)status} {text}");
        }
    }

    [Fact]
    public async Task An_https_issuer_makes_every_cookie_of_the_pages_Secure_whatever_the_request_arrived_as()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Identity:Issuer"] = "https://cms.example.com" });
        var host = setup.Host;
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = "ola@example.com", ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.Created);
        await host.Services.GetRequiredService<Jobs.JobScheduler>().RunPendingAsync(Ct);
        var token = LinkIn(LastTo(setup, "ola@example.com"), "invitation").Query;
        using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
        foreach (var path in new[] { "/auth/invitation" + token, "/auth/recover", "/oauth/device", "/auth/signin?return=%2Fauth%2Fdone" })
        {
            using var response = await http.GetAsync(new Uri(host.Address!, path), Ct);
            var cookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToList() : [];
            Assert.True(cookies.Count > 0, $"{path}: {(int)response.StatusCode}");
            Assert.All(cookies, c => Assert.Contains("; secure", c, StringComparison.OrdinalIgnoreCase));
        }
        var oidc = host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions>>().Get("aronia.oidc");
        Assert.Equal(Microsoft.AspNetCore.Http.CookieSecurePolicy.Always, oidc.CorrelationCookie.SecurePolicy);
        Assert.Equal(Microsoft.AspNetCore.Http.CookieSecurePolicy.Always, oidc.NonceCookie.SecurePolicy);
    }
}
