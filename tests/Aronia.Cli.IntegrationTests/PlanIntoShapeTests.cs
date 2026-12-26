using System.Text.Json.Nodes;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// <c>export --into</c> reads the plan file itself (docs/spec/08-agents.md#plans): a value of the wrong kind where it reads
/// one is <c>usage</c>/<c>badPlan</c> naming the file and the place, with the file left as it was. It refuses nothing the
/// host takes, so whatever it refuses <c>apply</c> refuses too, and it leaves names it doesn't know alone.
/// </summary>
public sealed class PlanIntoShapeTests
{
    private const string Namespace = "0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d";
    private const string Id = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90";

    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    /// <summary>A value of every JSON kind, and the empty and filled forms of the ones that hold others.</summary>
    private static readonly string[] Values = ["null", "true", "5", "1.5", "\"x\"", "[]", "{}", "[5]", "{\"a\":1}"];

    /// <summary>A plan with these steps, and one of its properties given as written.</summary>
    private static string Plan(string steps, string? name = null, string value = "")
    {
        var properties = new Dictionary<string, string>
        {
            ["version"] = "1",
            ["namespace"] = $"\"{Namespace}\"",
            ["changeset"] = """{ "title": "Shape" }""",
            ["steps"] = $"[ {steps} ]",
        };
        if (name is not null)
        {
            properties[name] = value;
        }
        return "{ " + string.Join(", ", properties.Select(p => $"\"{p.Key}\": {p.Value}")) + " }";
    }

    private static string Author(string rest) => $$"""{ "create": "author", "key": "kari", "fields": { "name": "Kari" }{{rest}} }""";

    private static string Article(string field, string value) =>
        Plan($$"""{ "create": "article", "key": "fjord", "site": "main", "locale": "en", "fields": { "heading": "Fjord", "publishedOn": "2026-10-14", "{{field}}": {{value}} } }""");

    /// <summary>
    /// Each place: its JSON Pointer as the problem names it, the plan with a value put there, and, where export reads the
    /// value, those of <see cref="Values"/> it takes there (null: it doesn't read it, and takes anything).
    /// </summary>
    private static IEnumerable<(string At, Func<string, string> Plan, string[]? Taken)> Places()
    {
        string[] none = [], nothing = ["null"], text = ["null", "\"x\""];
        string Top(string name, string v) => Plan("", name, v);
        yield return ("/version", v => Top("version", v), null);
        yield return ("/namespace", v => Top("namespace", v), none);
        yield return ("/changeset", v => Top("changeset", v), null);
        yield return ("/changeset/title", v => Top("changeset", $$"""{ "title": {{v}} }"""), null);
        yield return ("/publish", v => Top("publish", v), null);
        yield return ("/colour", v => Top("colour", v), null);
        yield return ("/steps", v => Top("steps", v), ["[]"]);
        yield return ("/steps/0", v => Plan(v), ["{}", "{\"a\":1}"]);
        yield return ("/steps/0/colour", v => Plan(Author($$""", "colour": {{v}}""")), null);
        yield return ("/steps/0/create", v => Plan($$"""{ "create": {{v}}, "key": "kari" }"""), text);
        yield return ("/steps/0/key", v => Plan($$"""{ "create": "author", "key": {{v}} }"""), text);
        yield return ("/steps/0/id", v => Plan(Author($$""", "id": {{v}}""")), nothing);
        yield return ("/steps/0/locale", v => Plan(Author($$""", "locale": {{v}}""")), text);
        foreach (var name in new[] { "site", "mode", "visibility", "publishedAt" })
        {
            yield return ($"/steps/0/{name}", v => Plan(Author($$""", "{{name}}": {{v}}""")), null);
        }
        yield return ("/steps/0/fields", v => Plan($$"""{ "create": "author", "key": "kari", "fields": {{v}} }"""), ["null", "{}", "{\"a\":1}"]);
        foreach (var name in new[] { "set", "move", "delete", "unpublish", "after", "before", "parent" })
        {
            var action = name is "set" or "move" or "delete" or "unpublish";
            string Step(string v) => action ? $$"""{ "{{name}}": {{v}} }""" : $$"""{ "move": "{{Id}}", "{{name}}": {{v}} }""";
            yield return ($"/steps/0/{name}", v => Plan(Step(v)), ["null", "{}", "{\"a\":1}"]);
            yield return ($"/steps/0/{name}/$key", v => Plan(Step($$"""{ "$key": {{v}} }""")), text);
            yield return ($"/steps/0/{name}/id", v => Plan(Step($$"""{ "id": {{v}} }""")), nothing);
            yield return ($"/steps/0/{name}/colour", v => Plan(Step($$"""{ "$key": "kari", "colour": {{v}} }""")), null);
        }
        yield return ("/steps/0/fields/body/$markdown", v => Article("body", $$"""{ "$markdown": {{v}} }"""), ["\"x\""]);
        yield return ("/steps/0/fields/body/$html", v => Article("body", $$"""{ "$html": {{v}} }"""), ["\"x\""]);
        yield return ("/steps/0/fields/body/$other", v => Article("body", $$"""{ "$other": {{v}} }"""), null);
        yield return ("/steps/0/fields/hero/$asset", v => Article("hero", $$"""{ "$asset": {{v}} }"""), ["\"x\"", "{}", "{\"a\":1}"]);
        yield return ("/steps/0/fields/hero/alt", v => Article("hero", $$"""{ "$asset": "@hero.png", "alt": {{v}} }"""), null);
        yield return ("/steps/0/fields/author/$key", v => Article("author", $$"""{ "$key": {{v}} }"""), null);
    }

    [Fact]
    public async Task Every_kind_of_value_at_each_place_is_refused_only_where_apply_refuses_it_too()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var file = Path.Combine(cli.Home, "plan.json");
        await File.WriteAllBytesAsync(Path.Combine(cli.Home, "hero.png"), Convert.FromBase64String(Png), TestContext.Current.CancellationToken);
        // An entry the environment has, so that the steps naming it are written again.
        await File.WriteAllTextAsync(file, Plan(Author("")).Replace("\"version\": 1", "\"version\": 1, \"publish\": true", StringComparison.Ordinal), TestContext.Current.CancellationToken);
        (await cli.RunAsync("apply", file)).Ok();
        // The plans with directives are valid but for the value tried, or the comparison would say nothing about them.
        foreach (var valid in new[] { Article("body", """{ "$markdown": "Hello." }"""), Article("hero", """{ "$asset": "@hero.png", "alt": "A dot" }""") })
        {
            await File.WriteAllTextAsync(file, valid, TestContext.Current.CancellationToken);
            (await cli.RunAsync("apply", file, "--dry-run")).Ok();
        }

        var failures = new List<string>();
        foreach (var (at, plan, taken) in Places())
        {
            foreach (var value in Values)
            {
                var written = plan(value);
                await File.WriteAllTextAsync(file, written, TestContext.Current.CancellationToken);
                // What applying makes of it, before export writes the file again.
                var applied = await cli.RunAsync("apply", file, "--dry-run");
                var result = await cli.RunAsync("export", "--into", file);
                var name = $"{at} = {value}";
                if (applied.Exit != 0 && (string?)applied.Problem["reason"] == "unexpected")
                {
                    failures.Add($"{name}: apply: {applied.Problem["message"]}");
                }
                if (result.Exit == 0)
                {
                    if (taken is not null && !taken.Contains(value))
                    {
                        failures.Add($"{name}: taken");
                    }
                    continue;
                }
                var reason = (string?)result.Problem["reason"];
                var message = (string?)result.Problem["message"] ?? "";
                var noNamespace = message.Contains("has no namespace", StringComparison.Ordinal);
                if (applied.Exit == 0 && !noNamespace)
                {
                    failures.Add($"{name}: apply takes it, export answers {reason}: {message}");
                }
                else if (reason != "badPlan" || (string?)result.Problem["code"] != "usage")
                {
                    failures.Add($"{name}: {reason}: {message}");
                }
                else if (taken is null || taken.Contains(value) && !noNamespace)
                {
                    failures.Add($"{name}: refused: {message}");
                }
                else if (!message.Contains("plan.json", StringComparison.Ordinal) || !noNamespace && !message.Contains(at, StringComparison.Ordinal))
                {
                    failures.Add($"{name}: doesn't name the place: {message}");
                }
                if (await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken) != written)
                {
                    failures.Add($"{name}: the file was written");
                }
            }
        }
        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }

    [Theory]
    [InlineData("plan.yaml", "version: 1\nnamespace: 5\nsteps: []\n", "/namespace")]
    [InlineData("plan.yaml", "version: 1\nnamespace: 0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d\nsteps: 5\n", "/steps")]
    [InlineData("plan.yaml", "version: 1\nnamespace: 0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d\nsteps:\n", "/steps")]
    [InlineData("plan.yaml", "version: 1\nnamespace: 0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d\nsteps:\n  - create: 5\n", "/steps/0/create")]
    [InlineData("plan.yaml", "version: 1\nnamespace: 0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d\nsteps:\n  - create: author\n    parent: { $key: 5 }\n", "/steps/0/parent/$key")]
    [InlineData("plan.yaml", "version: 1e999\nnamespace: 0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d\nsteps: []\n", "too large")]
    [InlineData("plan.yaml", "version: 1\nnamespace: 0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d\nchangeset: { title: \"\\U99999999\" }\nsteps: []\n", "code point")]
    [InlineData("plan.json", """{ "version": 1, "namespace": "0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d", "namespace": "x", "steps": [] }""", "twice")]
    [InlineData("plan.json", """{ "version": 1, "namespace": "0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d", "steps": [ { "create": "\ud800" } ] }""", "surrogate")]
    [InlineData("plan.json", """{ "version": 1, "namespace": "0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d", "steps": [ { "create": "author", "fields": { "portrait": { "$localFile": "/etc/hostname" } } } ] }""", "$localFile")]
    [InlineData("plan.json", """{ "version": 1, "namespace": "0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d", "steps": [ { "create": "author", "fields": { "portrait": { "$asset": "@a\u0000b" } } } ] }""", "NUL")]
    public async Task A_malformed_plan_is_left_as_it_was(string name, string plan, string named)
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var file = Path.Combine(cli.Home, name);
        await File.WriteAllTextAsync(file, plan, TestContext.Current.CancellationToken);
        var refused = await cli.RunAsync("export", "--into", file);
        Assert.Equal(1, refused.Exit);
        Assert.Equal("badPlan", (string?)refused.Problem["reason"]);
        Assert.Contains(name, (string?)refused.Problem["message"], StringComparison.Ordinal);
        Assert.Contains(named, (string?)refused.Problem["message"], StringComparison.Ordinal);
        Assert.Equal(plan, await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("""{ "version": 1, "publish": 5, "steps": [] }""", null)]
    [InlineData("""{ "version": 1, "publish": "yes", "steps": [] }""", null)]
    [InlineData("""{ "version": 1, "steps": [ { "create": "author", "fields": { "portrait": { "$asset": "@a\u0000b" } } } ] }""", "NUL")]
    [InlineData("""{ "version": 1, "steps": [ { "create": "author", "fields": { "name": { "$markdown": "@a\u0000b.md" } } } ] }""", "NUL")]
    public async Task Apply_refuses_what_it_used_to_fail_on(string plan, string? named)
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var file = Path.Combine(cli.Home, "plan.json");
        await File.WriteAllTextAsync(file, plan, TestContext.Current.CancellationToken);
        var refused = await cli.RunAsync("apply", file);
        Assert.NotEqual(0, refused.Exit);
        Assert.NotEqual("unexpected", (string?)refused.Problem["reason"]);
        if (named is not null)
        {
            Assert.Contains(named, (string?)refused.Problem["message"], StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_name_the_CLI_doesnt_know_is_kept_in_a_step_written_again()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var seed = Path.Combine(cli.Home, "seed.yaml");
        await File.WriteAllTextAsync(seed, $"version: 1\nnamespace: {Namespace}\npublish: true\nsteps:\n  - create: author\n    key: kari\n    fields: {{ name: Kari Nordmann }}\n",
            TestContext.Current.CancellationToken);
        (await cli.RunAsync("apply", seed)).Ok();

        // A newer host's: a property of the plan, the changeset, a step (the one written again), a target and a directive.
        var file = Path.Combine(cli.Home, "plan.json");
        await File.WriteAllTextAsync(file, $$"""
            { "version": 1, "namespace": "{{Namespace}}", "colour": "red", "changeset": { "title": "t", "colour": "green" },
              "steps": [
                { "create": "author", "flavour": "salt", "key": "kari", "shade": { "of": "blue" }, "fields": { "name": "Old" } },
                { "move": { "id": "{{Id}}", "colour": "blue" }, "extra": true },
                { "create": "author", "key": "gone", "id": "{{Id}}", "fields": { "name": { "$later": "x" } } }
              ] }
            """, TestContext.Current.CancellationToken);
        (await cli.RunAsync("export", "--into", file, "--type", "author")).Ok();

        var plan = JsonNode.Parse(await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken))!;
        Assert.Equal("red", (string?)plan["colour"]);
        Assert.Equal("green", (string?)plan["changeset"]!["colour"]);
        var steps = plan["steps"]!.AsArray();
        var kari = steps[0]!.AsObject();
        Assert.Equal("Kari Nordmann", (string?)kari["fields"]!["name"]);
        Assert.Equal(["create", "flavour", "key", "shade", "fields"], kari.Select(p => p.Key));
        Assert.Equal("blue", (string?)steps[1]!["move"]!["colour"]);
        Assert.True((bool?)steps[1]!["extra"]);
        Assert.Equal("x", (string?)steps[2]!["fields"]!["name"]!["$later"]);
    }

    [Theory]
    [InlineData("N")]
    [InlineData("B")]
    public async Task An_id_written_another_way_names_the_same_entry(string form)
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var parent = Guid.Parse("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f91");
        var child = Guid.Parse("0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f92");
        string Plan(string target, string under, string name) => $"version: 1\nnamespace: {Namespace}\npublish: true\nsteps:\n"
            + $"  - create: landingPage\n    key: up\n    id: {parent}\n    site: main\n    locale: en\n    fields: {{ heading: Up, slug: up }}\n"
            + $"  - create: landingPage\n    key: down\n    id: {child}\n    site: main\n    parent: {{ id: \"{under}\" }}\n    locale: en\n    fields: {{ heading: Down, slug: down }}\n"
            + $"  - set: {target}\n    locale: en\n    fields: {{ heading: {name} }}\n";
        var seed = Path.Combine(cli.Home, "seed.yaml");
        await File.WriteAllTextAsync(seed, Plan($"\"{child}\"", parent.ToString(), "Newer"), TestContext.Current.CancellationToken);
        (await cli.RunAsync("apply", seed)).Ok();

        foreach (var target in new[] { $"\"{child.ToString(form)}\"", $"{{ id: \"{child.ToString(form)}\" }}" })
        {
            var file = Path.Combine(cli.Home, "plan.yaml");
            await File.WriteAllTextAsync(file, Plan(target, parent.ToString(form), "Older"), TestContext.Current.CancellationToken);
            (await cli.RunAsync("export", "--into", file)).Ok();

            var written = await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken);
            // The set step is the entry's own: written again with it, never left to write the old title back.
            Assert.DoesNotContain("Older", written, StringComparison.Ordinal);
            Assert.Contains("heading: Newer", written, StringComparison.Ordinal);
            (await cli.RunAsync("apply", file, "--dry-run")).Ok();
        }
    }

    [Theory]
    [InlineData("steps:\n  - create: author\n    key: gone\n    fields: { name: Gone }\n")]
    [InlineData("steps: # the seed\n  # Gone.\n  - create: author\n    key: gone\n    fields: { name: Gone }\n\n# The end.\n")]
    public async Task A_plan_left_with_no_steps_says_so(string steps)
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var gone = Aronia.Plans.DeterministicId.Create(Guid.Parse(Namespace), "gone").ToString();
        var seed = Path.Combine(cli.Home, "seed.yaml");
        await File.WriteAllTextAsync(seed, $"version: 1\nnamespace: {Namespace}\npublish: true\nsteps:\n  - create: author\n    key: gone\n    fields: {{ name: Gone }}\n", TestContext.Current.CancellationToken);
        (await cli.RunAsync("apply", seed)).Ok();
        var delete = await cli.RunAsync("delete", gone);
        if (delete.Exit != 0)
        {
            (await cli.RunAsync("delete", gone, "--confirm", (string)delete.Problem["details"]!["confirmToken"]!)).Ok();
        }
        var file = Path.Combine(cli.Home, "plan.yaml");
        await File.WriteAllTextAsync(file, $"version: 1\nnamespace: {Namespace}\n" + steps, TestContext.Current.CancellationToken);

        (await cli.RunAsync("export", "--into", file)).Ok();

        Assert.Contains("steps: []", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        (await cli.RunAsync("apply", file, "--dry-run")).Ok();
    }

    [Theory]
    [InlineData("")]
    [InlineData("steps: []\n")]
    public async Task A_plan_without_steps_gets_the_entries(string steps)
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var file = Path.Combine(cli.Home, "plan.yaml");
        await File.WriteAllTextAsync(file, $"version: 1\nnamespace: {Namespace}\nchangeset: {{ title: Seed }}\n" + steps, TestContext.Current.CancellationToken);
        var seed = Path.Combine(cli.Home, "author.yaml");
        await File.WriteAllTextAsync(seed, $"version: 1\nnamespace: {Namespace}\npublish: true\nsteps:\n  - create: author\n    key: kari\n    fields: {{ name: Kari }}\n",
            TestContext.Current.CancellationToken);
        (await cli.RunAsync("apply", seed)).Ok();

        var merged = (await cli.RunAsync("export", "--into", file)).Ok();
        Assert.Equal(["author-kari"], merged.Data!["added"]!.AsArray().Select(k => (string?)k));
        Assert.Contains("name: Kari", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }
}
