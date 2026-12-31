using System.Text.Json.Nodes;

namespace Aronia.Cli.Tests;

/// <summary>Doctor's codegen finding: a project without codegen gets no warning, while a file at the default place is still checked.</summary>
public sealed class DoctorCodegenTests : IDisposable
{
    private static readonly string SampleManifest = File.ReadAllText(Repo.PathOf("samples", "Example.Model", "aronia.schema.json"));

    private readonly CliHarness _cli = new();

    public void Dispose() => _cli.Dispose();

    private void WriteProject(string? codegen = null)
    {
        _cli.Write("Example.Model/aronia.schema.json", SampleManifest);
        _cli.Write("aronia.json", codegen is null
            ? """{ "model": "Example.Model" }"""
            : $$"""{ "model": "Example.Model", "codegen": { "output": "{{codegen}}" } }""");
    }

    private async Task<JsonNode> CodegenFindingAsync() =>
        (await _cli.RunAsync("doctor")).Json["data"]!["findings"]!.AsArray().Single(f => (string?)f!["check"] == "codegen")!;

    [Fact]
    public async Task A_project_without_codegen_and_no_generated_file_is_ok()
    {
        WriteProject();

        var run = await _cli.RunAsync("doctor");

        Assert.Equal(0, run.ExitCode);
        var finding = run.Json["data"]!["findings"]!.AsArray().Single(f => (string?)f!["check"] == "codegen")!;
        Assert.Equal("ok", (string?)finding["severity"]);
        Assert.Contains("no codegen", (string?)finding["message"], StringComparison.Ordinal);
        Assert.Contains("no src/aronia.gen.ts", (string?)finding["message"], StringComparison.Ordinal);
        Assert.Null(finding["fix"]);

        var text = await _cli.RunAsync(terminal: true, "doctor");
        Assert.Equal(0, text.ExitCode);
        Assert.Contains("[ok  ] The project has no codegen", text.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("[warn]", text.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_current_file_at_the_default_place_without_codegen_config_is_ok()
    {
        WriteProject();
        Assert.Equal(0, (await _cli.RunAsync("codegen")).ExitCode);

        var finding = await CodegenFindingAsync();

        Assert.Equal("ok", (string?)finding["severity"]);
        Assert.Contains("src/aronia.gen.ts is current.", (string?)finding["message"], StringComparison.Ordinal);
        Assert.Null(finding["fix"]);
    }

    [Fact]
    public async Task A_stale_file_at_the_default_place_without_codegen_config_warns()
    {
        WriteProject();
        _cli.Write("src/aronia.gen.ts", "// old\n");

        var finding = await CodegenFindingAsync();

        Assert.Equal("warning", (string?)finding["severity"]);
        Assert.Contains("src/aronia.gen.ts is out of date with the manifest.", (string?)finding["message"], StringComparison.Ordinal);
        Assert.Equal("aronia codegen", (string?)finding["fix"]!["command"]);
    }

    [Fact]
    public async Task An_explicit_codegen_output_that_is_missing_still_warns()
    {
        WriteProject("web/src/aronia.gen.ts");

        var finding = await CodegenFindingAsync();

        Assert.Equal("warning", (string?)finding["severity"]);
        Assert.Contains("web/src/aronia.gen.ts is missing.", (string?)finding["message"], StringComparison.Ordinal);
        Assert.Equal("aronia codegen", (string?)finding["fix"]!["command"]);
    }
}
