using System.Text.Json.Nodes;

namespace Aronia.Cli.IntegrationTests;

/// <summary>
/// <c>export --into</c> reads the plan file itself (docs/spec/08-agents.md#plans): a value of the wrong kind anywhere in it
/// is <c>usage</c>/<c>badPlan</c> naming the file and the place, with the file left as it was, and a plan <c>apply</c>
/// takes is taken.
/// </summary>
public sealed class PlanIntoShapeTests
{
    private const string Namespace = "0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d";
    private const string Id = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90";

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

    private static string Field(string value) => Plan($$"""{ "create": "author", "key": "kari", "fields": { "name": "Kari", "portrait": {{value}} } }""");

    /// <summary>
    /// Each place: its JSON Pointer as the problem names it, the plan with a value put there, and the values of
    /// <see cref="Values"/> that <c>export --into</c> takes there.
    /// </summary>
    private static IEnumerable<(string At, Func<string, string> Plan, string[] Taken)> Places()
    {
        string[] none = [], nothing = ["null"], text = ["null", "\"x\""], mapping = ["null", "{}", "{\"a\":1}"];
        string Top(string name, string v) => Plan("", name, v);
        yield return ("/version", v => Top("version", v), ["5"]);
        yield return ("/namespace", v => Top("namespace", v), none);
        yield return ("/changeset", v => Top("changeset", v), nothing);
        yield return ("/changeset/title", v => Top("changeset", $$"""{ "title": {{v}} }"""), ["\"x\""]);
        yield return ("/changeset/description", v => Top("changeset", $$"""{ "title": "t", "description": {{v}} }"""), text);
        yield return ("/changeset/id", v => Top("changeset", $$"""{ "title": "t", "id": {{v}} }"""), nothing);
        yield return ("/publish", v => Top("publish", v), ["true"]);
        yield return ("/colour", v => Top("colour", v), none);
        yield return ("/steps", v => Top("steps", v), ["null", "[]"]);
        yield return ("/steps/0", v => Plan(v), none);
        yield return ("/steps/0/colour", v => Plan(Author($$""", "colour": {{v}}""")), none);
        yield return ("/steps/0/create", v => Plan($$"""{ "create": {{v}}, "key": "kari" }"""), ["\"x\""]);
        yield return ("/steps/0/key", v => Plan($$"""{ "create": "author", "key": {{v}} }"""), text);
        yield return ("/steps/0/id", v => Plan(Author($$""", "id": {{v}}""")), nothing);
        yield return ("/steps/0/site", v => Plan(Author($$""", "site": {{v}}""")), text);
        yield return ("/steps/0/locale", v => Plan(Author($$""", "locale": {{v}}""")), text);
        yield return ("/steps/0/mode", v => Plan(Author($$""", "mode": {{v}}""")), text);
        yield return ("/steps/0/fields", v => Plan($$"""{ "create": "author", "key": "kari", "fields": {{v}} }"""), mapping);
        yield return ("/steps/0/visibility", v => Plan(Author($$""", "visibility": {{v}}""")), ["null", "[]"]);
        yield return ("/steps/0/visibility/0", v => Plan(Author($$""", "visibility": [ {{v}} ]""")), ["\"x\""]);
        yield return ("/steps/0/publishedAt", v => Plan(Author($$""", "publishedAt": {{v}}""")), nothing);
        foreach (var name in new[] { "set", "move", "delete", "unpublish", "after", "before", "parent" })
        {
            var action = name is "set" or "move" or "delete" or "unpublish";
            string Step(string v) => action ? $$"""{ "{{name}}": {{v}} }""" : $$"""{ "move": "{{Id}}", "{{name}}": {{v}} }""";
            // A step needs an action; a parent or neighbour left empty is left out.
            yield return ($"/steps/0/{name}", v => Plan(Step(v)), action ? none : nothing);
            yield return ($"/steps/0/{name}/$key", v => Plan(Step($$"""{ "$key": {{v}} }""")), ["\"x\""]);
            yield return ($"/steps/0/{name}/id", v => Plan(Step($$"""{ "id": {{v}} }""")), none);
            yield return ($"/steps/0/{name}/colour", v => Plan(Step($$"""{ "$key": "kari", "colour": {{v}} }""")), none);
        }
        yield return ("/steps/0/parent/path", v => Plan($$"""{ "move": "{{Id}}", "parent": { "path": {{v}} } }"""), ["\"x\""]);
        yield return ("/steps/0/parent/locale", v => Plan($$"""{ "move": "{{Id}}", "parent": { "path": "/", "locale": {{v}} } }"""), text);
        foreach (var directive in new[] { "$key", "$markdown", "$html" })
        {
            yield return ($"/steps/0/fields/portrait/{directive}", v => Field($$"""{ "{{directive}}": {{v}} }"""), ["\"x\""]);
        }
        yield return ("/steps/0/fields/portrait/$other", v => Field($$"""{ "$other": {{v}} }"""), none);
        yield return ("/steps/0/fields/portrait/$key", v => Field($$"""{ "$key": "kari", "beside": {{v}} }"""), none);
        yield return ("/steps/0/fields/portrait/$asset", v => Field($$"""{ "$asset": {{v}} }"""), ["\"x\""]);
        yield return ("/steps/0/fields/portrait/$asset/sha256", v => Field($$"""{ "$asset": { "sha256": {{v}} } }"""), ["\"x\""]);
        yield return ("/steps/0/fields/portrait/$asset/name", v => Field($$"""{ "$asset": { "sha256": "x", "name": {{v}} } }"""), text);
        yield return ("/steps/0/fields/portrait/type", v => Field($$"""{ "$asset": "x", "type": {{v}} }"""), text);
        yield return ("/steps/0/fields/portrait/$blob", v => Field($$"""{ "$blob": {{v}} }"""), none);
        yield return ("/steps/0/fields/$key", v => Plan($$"""{ "create": "author", "fields": { "$key": {{v}} } }"""), none);
    }

    [Fact]
    public async Task Every_kind_of_value_at_each_place_is_taken_or_refused_with_the_place_and_the_file()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var file = Path.Combine(cli.Home, "plan.json");
        var failures = new List<string>();
        foreach (var (at, plan, taken) in Places())
        {
            foreach (var value in Values)
            {
                var written = plan(value);
                await File.WriteAllTextAsync(file, written, TestContext.Current.CancellationToken);
                // What applying makes of it, before export writes the file again.
                var applied = (await cli.RunAsync("apply", file, "--dry-run")).Exit == 0;
                var result = await cli.RunAsync("export", "--into", file);
                var name = $"{at} = {value}";
                if (result.Exit == 0)
                {
                    if (!taken.Contains(value))
                    {
                        failures.Add($"{name}: taken");
                    }
                    continue;
                }
                var reason = (string?)result.Problem["reason"];
                var message = (string?)result.Problem["message"] ?? (string?)result.Problem["detail"] ?? "";
                // The one plan apply takes and export can't: without a namespace there are no ids to export into.
                if (applied && !message.Contains("has no namespace", StringComparison.Ordinal))
                {
                    failures.Add($"{name}: apply takes it, export answers {reason}: {message}");
                }
                else if (reason != "badPlan" || (string?)result.Problem["code"] != "usage")
                {
                    failures.Add($"{name}: {reason}: {message}");
                }
                else if (taken.Contains(value))
                {
                    failures.Add($"{name}: refused: {message}");
                }
                else if (!message.Contains("plan.json", StringComparison.Ordinal) || !message.Contains(at.Split('/')[^1], StringComparison.Ordinal) && !message.Contains(at[..at.LastIndexOf('/')], StringComparison.Ordinal))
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
    [InlineData("plan.yaml", "version: 1\nnamespace: 0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d\nsteps:\n  - create: 5\n", "/steps/0/create")]
    [InlineData("plan.yaml", "version: 1\nnamespace: 0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d\nsteps:\n  - create: author\n    parent: { $key: 5 }\n", "/steps/0/parent/$key")]
    [InlineData("plan.json", """{ "version": 1, "namespace": "0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d", "namespace": "x", "steps": [] }""", "twice")]
    [InlineData("plan.json", """{ "version": 1, "namespace": "0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d", "steps": [ { "create": "\ud800" } ] }""", "surrogate")]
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
        Assert.Contains(name, refused.Problem.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains(named, refused.Problem.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(plan, await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("")]
    [InlineData("steps:\n")]
    [InlineData("steps: []\n")]
    public async Task A_plan_without_steps_gets_the_entries(string steps)
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var file = Path.Combine(cli.Home, "plan.yaml");
        await File.WriteAllTextAsync(file, "version: 1\nnamespace: 0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d\nchangeset: { title: Seed }\n" + steps, TestContext.Current.CancellationToken);
        var seed = Path.Combine(cli.Home, "author.yaml");
        await File.WriteAllTextAsync(seed, "version: 1\nnamespace: 0b2c7a5e-4b59-4c37-9e7e-1d2f3a4b5c6d\npublish: true\nsteps:\n  - create: author\n    key: kari\n    fields: { name: Kari }\n",
            TestContext.Current.CancellationToken);
        (await cli.RunAsync("apply", seed)).Ok();

        var merged = (await cli.RunAsync("export", "--into", file)).Ok();
        Assert.Equal(["author-kari"], merged.Data!["added"]!.AsArray().Select(k => (string?)k));
        Assert.Contains("name: Kari", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }
}
