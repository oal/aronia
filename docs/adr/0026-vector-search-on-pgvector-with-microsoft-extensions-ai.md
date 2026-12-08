# Vector search on pgvector, with Microsoft.Extensions.AI's embedding generators

Vector and hybrid search (docs/spec/10-platform.md#search, M10-A) needs two things that are hard to change once sites
depend on them: where the embeddings live, and what interface turns text into embeddings. The spec named pgvector and
an `IEmbeddingProvider` of our own. We kept pgvector and chose **Microsoft.Extensions.AI's
`IEmbeddingGenerator<string, Embedding<float>>` as that interface**, with two small generators of our own over plain
HTTP (an OpenAI-compatible `/embeddings` endpoint and Ollama's `/api/embed`) for hosts that don't bring one.

**pgvector in the host's database.** The embeddings sit next to the published documents in the system schema
(`vector_chunks`), so a vector search is one SQL statement that joins the nearest chunks to the read source (a preview
stack's relation included) and applies visibility exactly as full-text search does, and hybrid ranking is a reciprocal
rank fusion of two subqueries in that statement. A separate vector database would need its own copy of visibility,
sites, locales and stacks, kept in step by another consumer, and a second query per search. The extension is created by
the package's startup task, not the system migrations, so a host without vector search needs no pgvector. The column's
dimension is fixed (the HNSW index needs it), so another model or dimension drops and rebuilds the chunks; the chunks'
text hashes let a rebuild under the same model reuse what is stored.

**Microsoft.Extensions.AI's generator interface.** It is the abstraction .NET's AI libraries implement (OpenAI's and
Azure's SDKs, OllamaSharp, Semantic Kernel's connectors, ONNX runtimes), it carries the model id and dimensions as
metadata, and on .NET 10 the abstractions package has no dependencies (the host already had it transitively through the
MCP SDK). A host that wants a provider we don't build in registers any generator; one that doesn't sets
`Aronia:Search:Vector:Provider` and gets ours, which go through `SafeHttp` and never log the key.

## Considered options

- **Our own `IEmbeddingProvider`** (the spec's name): no dependency, but every provider would need an adapter written
  for Aronia, and hosts that already use Microsoft.Extensions.AI would wrap one interface in another.
- **Microsoft.Extensions.AI's `IEmbeddingGenerator` (chosen):** the common interface; a small, dependency-free package.
- **A vendor SDK** (OpenAI's) as the built-in provider: heavier, and it would pull a vendor into every host that uses
  vector search with Ollama or another compatible server; plain HTTP covers the compatible APIs.
- **A separate vector store** (Qdrant, Azure AI Search): scales past what one Postgres does, but loses the single
  statement that applies visibility and stacks, and adds an operational dependency; a module can still add one later.

## Consequences

- Vector search needs pgvector (0.8 or later for iterative index scans) and the right to create the extension.
- A preview stack's drafted documents rank by full text only: embedding them per request would call the provider on
  reads. Semantic search in a stack shows the published documents the stack doesn't replace.
- The embeddings trail publishing as the full-text index does, and cost provider calls at indexing time only (search
  embeds the query text once per distinct text, cached in memory).
