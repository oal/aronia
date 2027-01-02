# Add semantic search

Search published content by meaning with pgvector and an embedding model: OpenAI, Ollama, or your own.

> **At a glance**
>
> `Aronia.Search.Vector` adds `semantic` and `hybrid` modes to Query API search by embedding each published entry's `[Title]` and `[Searchable]` fields without a visibility and without `[PersonalData]` (including a title that is a personal-data field's text, and permission-gated nested fields) in PostgreSQL. It requires the `pgvector` extension and a `worker` host to build the index, and does not support SQLite.
>
> - Check [what it needs](/docs/how-to/semantic-search#what-it-needs) first: `pgvector` must be created by a superuser (or enabled in your managed database), and locally `dotnet aronia dev` uses plain Postgres so switch the image in Aspire to [try it locally](/docs/how-to/semantic-search#try-it-locally).
> - Set both `Model` and `Dimensions` when you [choose a model](/docs/how-to/semantic-search#choose-a-model), because the host will not start without them and changing either rebuilds the index on the next startup of a host with the CMS.
> - Pass `mode=semantic` or `mode=hybrid` over REST (or `mode: SEMANTIC` / `HYBRID` in GraphQL) to [query it](/docs/how-to/semantic-search#query-it); the JS client's `search` and Razor `SiteReader.Search` run full-text search only.
> - Review [budgets and fallback](/docs/how-to/semantic-search#budgets-and-fallback): when query embedding budgets or rate limits are reached, searches fall back to full-text ranking with `Aronia-Search-Fallback: fts` (REST and batch) and `Cache-Control: no-store`.

Aronia's built-in [search](/docs/topics/search) matches words. `Aronia.Search.Vector` adds search by meaning, so a search for "automobile" finds an article about picking a family car. It stores embeddings of your published content in PostgreSQL with the `pgvector` extension and adds two modes to Query API search: `semantic` ranks by meaning alone, and `hybrid` combines meaning with full-text search.

You can generate embeddings with OpenAI, an Ollama model on your own machine, any OpenAI-compatible endpoint, or a custom embedding generator. See [Configuration](/docs/ref/configuration) for every setting and [Search](/docs/topics/search#semantic-and-hybrid-vector-search) for how semantic and hybrid search work and what the provider receives.

## What it needs

You need PostgreSQL with the `pgvector` extension. [SQLite storage](/docs/how-to/sqlite) is not supported. When the `vector` extension is not already installed, the host creates it in Aronia's schema at startup.

> **Warning: Creating the extension needs the right to create it**
>
> Because `pgvector` is not a trusted extension, connect as a superuser or have a superuser create the extension in the database first. The host finds it in whichever schema it is installed in.

Locally, use `pgvector/pgvector:pg18` instead of `postgres:18`. Managed PostgreSQL services usually let you enable `pgvector` in database settings.

You need an embedding model. Each published document is embedded when published and again whenever it changes, and each new search query is embedded once. Hosted models charge per API call. See [Budgets and fallback](/docs/how-to/semantic-search#budgets-and-fallback) for rate and concurrency limits.

You need a host with the `worker` role. The vector indexer runs in `worker` hosts alongside the full-text indexer. A [site-only host](/docs/how-to/site-only-hosts) reads the index created by the CMS host.

Hosts without `Aronia.Search.Vector` do not create the extension or tables. They are created only when you call `AddVectorSearch()`. A site-only host never creates or rebuilds the index. It checks once for an index made by the CMS host when it finishes waiting for the database. If the CMS host creates or rebuilds an index after that, whether for the first time or for a new `Model` or `Dimensions`, restart the site-only host. Until the CMS host makes an index for the configured `Model` and `Dimensions`, the site-only host reports `notSupported`.

## Install and register it

Add the package at the same version as your other Aronia packages. In a project made from the template, add it to `Directory.Packages.props`:

```xml
<PackageVersion Include="Aronia.Search.Vector" Version="$(AroniaVersion)" />
```

Reference it from the host project:

```xml
<PackageReference Include="Aronia.Search.Vector" />
```

Then call `AddVectorSearch()` in the host's `Program.cs`:

```csharp
using Aronia.Search.Vector;

builder.AddAronia(cms => cms
    .UsePostgres(connectionString)
    .AddContentModel<SiteModel>()
    .AddSite<MainSite>()
    .AddVectorSearch());
```

`AddVectorSearch` reads `Aronia:Search:Vector`. You can also pass a callback that runs after configuration binding to set options in code:

```csharp
cms.AddVectorSearch(o => o.MaxChunksPerDocument = 16);
```

Vector search embeds the text chosen by `SearchFields(..., personal: false)`. Unlike full-text search, which still indexes `[PersonalData]` `[Searchable]` fields, vector search excludes:

- `[PersonalData]` fields, including a title whose text comes from a `[PersonalData]` field.
- `[Searchable]` fields inside components or plain objects that require a permission, along with everything nested under them.
- Shared components, which are not followed.

Each entry's `[Title]` and remaining `[Searchable]` fields without a visibility rule are embedded, including those on embedded components and plain objects.

Referenced titles from `[Searchable]` references are never embedded, so renaming a referenced entry does not re-embed its referrers. Hybrid search still finds them through full-text search. Add `[Searchable]` to fields with descriptive text, such as a summary and body.

## Choose a model

`Model` and `Dimensions` are required, and the host will not start without them. `Dimensions` sets the expected vector length from `1` to `2000`. An embedding of a different length causes an error. Both the built-in generators and Aronia's calls to a custom generator always request `Dimensions`, so the provider must accept a `dimensions` request or return vectors of that exact length. Changing `Model` or `Dimensions` on a CMS host drops the index at the next startup and rebuilds it from the published documents.

Long text is split into 1,500-character chunks with a 200-character overlap, up to 64 chunks per document. Text beyond that limit is not embedded.

### OpenAI

```json
{
  "Aronia": {
    "Search": {
      "Vector": {
        "Provider": "openai",
        "Model": "text-embedding-3-small",
        "Dimensions": 1536
      }
    }
  }
}
```

Put the API key in an environment variable or secret store instead of `appsettings.json`:

```sh
Aronia__Search__Vector__ApiKey=sk-...
```

The key is sent as a bearer token and never logged.

### Ollama

To embed on your own machine, run [Ollama](https://ollama.com), pull a model, and configure the host to use it:

```sh
ollama pull nomic-embed-text
```

```json
{
  "Aronia": {
    "Search": {
      "Vector": {
        "Provider": "ollama",
        "Model": "nomic-embed-text",
        "Dimensions": 768
      }
    }
  }
}
```

`Provider: ollama` calls Ollama's `/api/embed` endpoint at `Endpoint`, which defaults to `http://localhost:11434`.

### Other OpenAI-compatible endpoints

`Provider: openai` works with any service that implements OpenAI's `POST /embeddings` endpoint, including Azure OpenAI's v1 API, vLLM, LM Studio, and Ollama's `/v1` API. Set `Endpoint` to the base URL before `/embeddings`:

```json
{
  "Aronia": {
    "Search": {
      "Vector": {
        "Provider": "openai",
        "Endpoint": "http://localhost:1234/v1",
        "Model": "text-embedding-nomic-embed-text-v1.5",
        "Dimensions": 768
      }
    }
  }
}
```

### Private networks

> **Warning: Private-network endpoints need explicit opt-in**
>
> The host refuses to call a provider on a private network or loopback unless `Endpoint` explicitly names `localhost` or a literal non-public address (loopback, private, link-local, CGNAT, reserved, or multicast). If `Endpoint` uses a hostname that resolves to a private address, such as `http://ollama:11434` in a Compose network, set `AllowPrivateNetworks: true`.

### Your own embedding generator

Embeddings come through `IEmbeddingGenerator<string, Embedding<float>>` from `Microsoft.Extensions.AI`. If you register one in the host's services, Aronia uses it instead of `Provider`, `Endpoint`, and `ApiKey`. Any generator that implements the interface works, such as one from OpenAI's SDK through `Microsoft.Extensions.AI.OpenAI`:

```csharp
using Microsoft.Extensions.AI;
using OpenAI.Embeddings;

builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(
    new EmbeddingClient("text-embedding-3-small", builder.Configuration["OpenAI:ApiKey"]).AsIEmbeddingGenerator());
```

`Model` and `Dimensions` are still required. Aronia records which model built the index and checks every embedding's length against `Dimensions`.

## Query it

Pass `mode` to the Query API search endpoint. The default `fts` runs full-text search, `semantic` ranks by meaning, and `hybrid` merges full-text and semantic results by reciprocal rank. Entries found by both methods receive contributions from each list and rank higher:

```http
GET /api/query/v1/search?site=main&locale=en&q=automobile&mode=semantic
GET /api/query/v1/search?site=main&locale=en&q=automobile&mode=hybrid&snippet=true
```

Other search parameters (`type`, `where`, `select`, `limit`, `offset`, `cursor`, `count`, and `snippet`) and visibility rules work the same way as in full-text search. In `semantic` mode and for meaning-only `hybrid` hits, `snippet` still highlights words from `q` in the searchable text. A hit found only by meaning can therefore return a snippet with no highlighted matches. Any `where` filter narrows documents before the nearest candidates are chosen, and readers find only entries they can read.

With `count=exact`, semantic and hybrid search return the number of ranked documents with `totalKind: "ranked"`, and `offset` works within that ranked list. If a search falls back to full text (`searchFallback`) or exact ranking times out (`searchApproximate`), an `offset` page can repeat or miss hits from the page before. Follow `next` to avoid that.

A semantic search ranks at most `Candidates` nearest documents (`200` by default), each by its nearest matching chunk, so pagination stops there. See [Exact ranking and its deadline](/docs/topics/search#exact-ranking-and-its-deadline).

In [GraphQL](/docs/ref/graphql), `search` takes `mode` as an enum:

```graphql
query {
  search(site: "main", q: "automobile", mode: SEMANTIC) {
    nodes { id }
  }
}
```

A search in a [batch](/docs/ref/query-api) takes `mode` too.

> **Note: The JavaScript client and Razor search run full-text only**
>
> The JavaScript client's `search` and the Razor `SiteReader`'s `Search` run full-text search only. To search by meaning from a front end, call the REST endpoint or GraphQL.

In a preview, drafted entries rank by full text only because embeddings are not computed per request. `hybrid` finds drafted entries, while `semantic` shows published entries that the preview does not replace.

### Errors

The single REST search endpoint returns the status codes listed here. GraphQL returns HTTP 200 with a field error carrying the same code, reason, and status in `extensions`. A batch returns HTTP 200 with the problem embedded under the sub-query name.

| Response | When |
| --- | --- |
| `400` `usage`, reason `notSupported` | The host has no vector search, the index isn't ready yet, or on a site-only host the CMS host hasn't made an index for this model and dimensions yet. |
| `400` `usage`, reason `badInput` | `mode` isn't `fts`, `semantic`, or `hybrid`. |
| `503` `unavailable`, reason `embeddingsUnavailable` | The provider failed to embed the search text. Try again, or search with `mode=fts`. |

## Budgets and fallback

Every uncached search query costs a provider call, and anyone can send a search request. These settings limit what the host can request from the provider:

| Key | Default | What it bounds |
| --- | --- | --- |
| `MaxRequestsPerMinute` | `300` | The indexer's requests per minute (`0` is no limit). It waits when it reaches the limit. |
| `BatchSize` | `64` | Texts per indexer request. |
| `MaxQueryEmbeddingsPerMinute` | `120` | Provider calls for search text per replica per minute (`0` is no limit). |
| `MaxConcurrentQueryEmbeddings` | `4` | Provider calls for search text at once per replica. |
| `QueryCacheSize` | `1024` | Search texts whose embeddings each replica keeps in memory, so a repeated search costs nothing. |
| `RequestTimeout` | `00:01:00` | How long a provider call can take. |

The `Search` rate limit policy ([`Aronia:RateLimits:Search`](/docs/ref/configuration#default-rate-limit-policies), 300 per actor and 30 per network by default) also counts the search texts each caller sends to the provider.

The indexer budget and the search budget are separate, and both use the same provider key. Their sum is the total requests one replica can send to the provider.

A search that exceeds its budgets or the caller's `Search` rate limit falls back to full-text ranking instead of failing. The host signals the fallback in three places:

- The `Aronia-Search-Fallback: fts` response header (REST and batch).
- A `searchFallback` warning in `meta.warnings` (REST and each batch sub-query) or `extensions.warnings` (GraphQL).
- `Cache-Control: no-store`, so caches do not store the full-text response under the semantic URL.

The next page of a search that fell back continues in full text. A front end can show the results as they are or tell the visitor that results are ranked by words for now.

## Rebuild the index

When a field gets `[PersonalData]` or `[Visibility]`, the indexer removes the affected types' chunks and rebuilds the index without that field. Text already sent to the provider can't be recalled. If old and new workers ran side by side during that deploy, rebuild once more after the last old worker stops, because an old worker may have embedded an entry by the old rule.

Use Aronia's schema in the statement. It is `aronia` by default, or the value set on `PostgresStorageOptions.Schema` through `UsePostgres`:

```sql
UPDATE <schema>.vector_meta SET fields = NULL, built_at = NULL WHERE id = 1;
```

## Restored databases

A database restored from another environment runs in [restored mode](/docs/topics/sync) until you adopt it with `dotnet aronia env adopt`. In non-production environments, restored mode stops the host from calling the embedding provider. The indexer pauses, and semantic and hybrid searches fall back to full text with the fallback header and warning. Production environments keep outbound work on, so a restored database in production is still embedded and searched by meaning. Once the copy is adopted, the indexer catches up.

## Test it

Your [tests](/docs/how-to/testing) should not call a live embedding model. Register a deterministic generator instead, and start the test host on the pgvector server from `Aronia.Testing` by passing `server: await AroniaPostgres.GetVectorAsync()`. The first test that requests it starts a second container from `docker.io/pgvector/pgvector:pg18`. Set `ARONIA_TEST_PGVECTOR_IMAGE` to change the image, or `ARONIA_TEST_PGVECTOR` to point to your own server instead.

This generator puts words about the same topic on the same axis, which is enough to test finding a page by meaning:

```csharp
using Microsoft.Extensions.AI;

/// <summary>Words about cars on one axis, about baking on another, everything else on a third.</summary>
public sealed class TopicEmbeddings : IEmbeddingGenerator<string, Embedding<float>>
{
    private static readonly string[][] Topics =
    [
        ["car", "cars", "automobile", "vehicle", "driving"],
        ["cake", "baking", "bread", "oven"],
    ];

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(text => new Embedding<float>(Embed(text)))));

    private static float[] Embed(string text)
    {
        var vector = new float[Topics.Length + 1];
        foreach (var word in text.ToLowerInvariant().Split(' ', '.', ','))
        {
            var topic = Array.FindIndex(Topics, t => t.Contains(word));
            vector[topic >= 0 ? topic : Topics.Length] += topic >= 0 ? 1f : 0.1f;
        }
        return vector;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}
```

The test registers the generator, publishes two pages, runs the indexers, and searches:

```csharp
using System.Text.Json.Nodes;
using Aronia.Search;
using Aronia.Search.Vector;
using Aronia.Testing;
using AroniaStarter.Model;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

private static CancellationToken Ct => TestContext.Current.CancellationToken;

[Fact]
public async Task A_search_finds_a_page_by_meaning()
{
    await using var host = await AroniaTestHost.StartAsync<StarterModel>(cms =>
    {
        cms.AddSite<MainSite>().AddVectorSearch(o =>
        {
            o.Model = "topics";
            o.Dimensions = 3;
            o.MaxRequestsPerMinute = 0;
        });
        cms.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new TopicEmbeddings());
    }, server: await AroniaPostgres.GetVectorAsync());

    var home = await host.CreateAsync(new Page { Heading = "Home" }, MainSite.Definition, slug: "home");
    await host.PublishAsync(home.Entry.Id);
    var cars = await host.CreateAsync(new Page { Heading = "Picking a family car" }, MainSite.Definition, slug: "cars", parent: home.Entry.Id);
    await host.PublishAsync(cars.Entry.Id);
    var bread = await host.CreateAsync(new Page { Heading = "Baking bread at home" }, MainSite.Definition, slug: "bread", parent: home.Entry.Id);
    await host.PublishAsync(bread.Entry.Id);

    // The indexers run on the worker, which the test host doesn't run.
    await host.WaitForEventsAsync(Ct);
    await host.Services.GetRequiredService<VectorIndexer>().RunAsync(Ct);
    await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);

    var found = JsonNode.Parse(await host.Query.GetStringAsync(
        new Uri("search?site=main&q=automobile&mode=semantic", UriKind.Relative), Ct))!;
    Assert.Equal(cars.Entry.Id.ToString(), (string?)found["items"]![0]!["id"]);
}
```

No page contains "automobile", so full-text search finds nothing. Semantic search ranks the car page first. Keep the generator's output length equal to `Dimensions`.

## Try it locally

Your local database also needs `pgvector`. `dotnet aronia dev` runs plain `postgres:18`, so it cannot create the `vector` extension. With [Aspire](/docs/how-to/aspire), switch the PostgreSQL resource created by `AddAronia` to the `pgvector` image:

```csharp
var aronia = builder.AddAronia<Projects.Example_Cms>("cms");
builder.CreateResourceBuilder(aronia.Database.Resource.Parent).WithImage("pgvector/pgvector", "pg18");
```

The `pgvector` image is PostgreSQL 18 with the extension added, so the existing volume keeps working. Then run Ollama with a model, as in [Ollama](/docs/how-to/semantic-search#ollama), and configure the host for it.

Source: https://getaronia.com/docs/how-to/semantic-search
