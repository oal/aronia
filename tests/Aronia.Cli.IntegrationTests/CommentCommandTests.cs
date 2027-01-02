namespace Aronia.Cli.IntegrationTests;

/// <summary><c>aronia comments</c> (docs/spec/15-comments.md) against a host.</summary>
public sealed class CommentCommandTests
{
    [Fact]
    public async Task A_comment_is_written_answered_marked_fixed_resolved_reopened_and_deleted()
    {
        await using var host = await SampleHost.StartAsync();
        using var cli = new CliSession(host);
        await cli.LoginAsync();
        var author = (string)(await cli.RunAsync("create", "author", "name=Kari", "--shared")).Ok().Data!["entry"]!["id"]!;
        var added = (await cli.RunAsync("comments", "add", author, "Use the full name.", "--path", "name", "--quote", "Kari")).Ok().Data!;
        var id = (string)added["id"]!;
        Assert.Equal(("name", "Kari", false), ((string?)added["anchor"]!["path"], (string?)added["anchor"]!["quote"], (bool)added["textChanged"]!));

        var reply = (string)(await cli.RunAsync("comments", "reply", id, "What is it?")).Ok().Data!["replies"]![0]!["id"]!;
        var changeset = (string)(await cli.RunAsync("cs", "new", "Names")).Ok().Data!["id"]!;
        var marked = (await cli.RunAsync("comments", "fixed", id, "--changeset", changeset, "--reply", "Done.")).Ok().Data!;
        Assert.Equal((changeset, 2), ((string?)marked["fixedIn"]!["changeset"], marked["replies"]!.AsArray().Count));

        var text = (await cli.RunAsync("comments", "list", "--fixed-in", changeset, "--text")).Ok().Out;
        Assert.Contains($"{id}  open, fixed in {changeset}", text, StringComparison.Ordinal);
        Assert.Contains("name (en): \"Kari\"", text, StringComparison.Ordinal);
        Assert.Contains("Done.", text, StringComparison.Ordinal);

        Assert.Equal("resolved", (string?)(await cli.RunAsync("comments", "resolve", id)).Ok().Data!["state"]);
        Assert.Equal(0, (int)(await cli.RunAsync("comments", "ls", "--entry", author)).Ok().Data!["total"]!);
        Assert.Equal(1, (int)(await cli.RunAsync("comments", "ls", "--entry", Guid.CreateVersion7().ToString(), "--entry", author, "--state", "all")).Ok().Data!["total"]!);
        Assert.Equal("open", (string?)(await cli.RunAsync("comments", "reopen", id)).Ok().Data!["state"]);

        (await cli.RunAsync("comments", "delete", id, "--reply", reply)).Ok();
        Assert.Single((await cli.RunAsync("comments", "ls", id)).Ok().Data!["items"]![0]!["replies"]!.AsArray());
        (await cli.RunAsync("comments", "delete", id)).Ok();
        Assert.Equal(0, (int)(await cli.RunAsync("comments", "ls", "--state", "all")).Ok().Data!["total"]!);
    }
}
