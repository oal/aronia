using System.Net;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;
using Aronia.Cli.Output;

namespace Aronia.Cli.Tests;

/// <summary>Calling an operation reads the catalog without the details only the describing commands use.</summary>
public sealed class CatalogLoadingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aronia-catalog-").FullName;
    private readonly Dictionary<string, string> _env = new(StringComparer.Ordinal);
    private int _fetches;

    public CatalogLoadingTests()
    {
        _env["ARONIA_CONFIG_DIR"] = Path.Combine(_dir, "config");
        _env["ARONIA_DEV_LOCK_DIR"] = Path.Combine(_dir, "dev-locks");
        _env["ARONIA_TOKEN"] = "aru_secret_token_value";
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static JsonObject Meta() => new()
    {
        ["version"] = CliOutput.Version, ["environment"] = "development", ["catalogHash"] = "sha256:big", ["schemaHash"] = "s",
        ["actor"] = new JsonObject { ["kind"] = "user", ["id"] = "dev", ["name"] = "Dev" },
        ["permissions"] = new JsonArray(), ["scopes"] = new JsonArray(), ["features"] = new JsonArray(),
    };

    private static JsonObject Catalog()
    {
        var reasons = new JsonArray();
        for (var i = 0; i < 100; i++)
        {
            reasons.Add(new JsonObject { ["code"] = "code" + i, ["reason"] = "reason" + i, ["description"] = "What happened, number " + i + ".", ["hint"] = "What to do, number " + i + "." });
        }
        return new JsonObject
        {
            ["items"] = new JsonArray(new JsonObject
            {
                ["name"] = "things.get", ["effect"] = "read", ["scope"] = "content:read", ["summary"] = "Gets a thing.",
                ["file"] = true,
                ["http"] = new JsonObject { ["method"] = "GET", ["path"] = "/api/authoring/v1/things/{id}", ["successStatus"] = 200 },
                ["input"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["id"] = new JsonObject { ["type"] = "string" } } },
                ["result"] = new JsonObject { ["type"] = "object" },
                ["examples"] = new JsonArray(new JsonObject { ["summary"] = "An example", ["input"] = new JsonObject { ["id"] = "1" } }),
                ["reasons"] = reasons,
            }),
        };
    }

    private CliContext Context() => new()
    {
        Out = TextWriter.Null,
        Error = TextWriter.Null,
        In = TextReader.Null,
        IsTerminal = false,
        WorkingDirectory = _dir,
        GetEnvironmentVariable = name => _env.GetValueOrDefault(name),
        CreateHttpHandler = () => new Handler(this),
        DownloadIdleTimeout = TimeSpan.FromMinutes(1),
        Delay = (_, _) => Task.CompletedTask,
    };

    private sealed class Handler(CatalogLoadingTests owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/api/authoring/v1/operations")
            {
                Interlocked.Increment(ref owner._fetches);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(Catalog().ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
                });
            }
            var body = request.RequestUri.AbsolutePath.EndsWith("/meta", StringComparison.Ordinal) ? Meta() : new JsonObject();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json") });
        }
    }

    private Connection Open() => Connection.Open(Context(), new CliOutput(Context(), OutputFormat.Json), "http://cms.example.com");

    [Fact]
    public async Task Dispatch_reads_the_catalog_without_the_schemas_examples_or_reasons()
    {
        var ct = TestContext.Current.CancellationToken;
        using (var first = Open())
        {
            var full = await first.CatalogAsync(ct);
            var operation = full.Get("things.get");
            Assert.NotNull(operation.Input);
            Assert.NotNull(operation.Result);
            Assert.Equal(100, operation.Reasons.Count);
            Assert.Single(operation.Examples);
            Assert.Equal(1, _fetches);
        }
        using (var second = Open())
        {
            var catalog = await second.DispatchCatalogAsync(ct);
            var operation = catalog.Get("things.get");
            Assert.Equal("things.get", operation.Name);
            Assert.Equal("/api/authoring/v1/things/{id}", operation.Http?.Path);
            Assert.Equal("Gets a thing.", operation.Summary);
            Assert.True(operation.IsRead);
            Assert.True(operation.File);
            Assert.Null(operation.Input);
            Assert.Null(operation.Result);
            Assert.Empty(operation.Reasons);
            Assert.Empty(operation.Examples);
            Assert.Null(operation.McpTool);
            Assert.Equal(1, _fetches);
        }
    }

    [Fact]
    public async Task Dispatch_keeps_its_part_of_the_catalog_in_a_small_file_and_reads_only_that()
    {
        var ct = TestContext.Current.CancellationToken;
        async Task<CatalogOperation> DispatchAsync()
        {
            using var connection = Open();
            return (await connection.DispatchCatalogAsync(ct)).Get("things.get");
        }
        var first = await DispatchAsync();
        Assert.Equal(1, _fetches);
        var files = Directory.GetFiles(Path.Combine(_dir, "config", "cache")).Select(f => new FileInfo(f)).OrderBy(f => f.Length).ToList();
        Assert.Equal(2, files.Count);
        Assert.Contains(CatalogSummaryList.Shape, files[0].Name, StringComparison.Ordinal);
        Assert.True(files[0].Length * 10 < files[1].Length, $"{files[0].Length} and {files[1].Length} bytes");

        // The whole catalog isn't read: it could be gone.
        File.Delete(files[1].FullName);
        var second = await DispatchAsync();
        Assert.Equal(1, _fetches);
        Assert.Equal((first.Name, first.Effect, first.Scope, first.Summary, first.File, first.Http), (second.Name, second.Effect, second.Scope, second.Summary, second.File, second.Http));

        // A command that describes operations still gets all of it.
        using (var described = Open())
        {
            Assert.Equal(100, (await described.CatalogAsync(ct)).Get("things.get").Reasons.Count);
        }
        Assert.Equal(2, _fetches);

        // A small file that was changed isn't used, and is made again from the whole one.
        var tampered = File.ReadAllText(files[0].FullName).Replace("/things/", "/tampered/", StringComparison.Ordinal);
        File.WriteAllText(files[0].FullName, tampered);
        Assert.Equal("/api/authoring/v1/things/{id}", (await DispatchAsync()).Http?.Path);
        Assert.Equal(2, _fetches);
        Assert.NotEqual(tampered, File.ReadAllText(files[0].FullName));
    }
}
