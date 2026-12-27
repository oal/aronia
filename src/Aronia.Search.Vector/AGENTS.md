# Vector search

- Vector search (M10-A, `src/Aronia.Search.Vector`): the package makes its own tables at startup (`VectorStartup`, an
  `IAroniaStartupTask`), never in the system migrations; the SQL that ranks lives in `Aronia.Postgres`' `SearchSql`
  (`Nearest`, and the fusion in `Compile`) beside full text, so read sources and visibility stay in one place. The provider never gets
  `[PersonalData]` or a field with a visibility (`EmbeddedFields`, remembered in `vector_meta.fields`: a change removes chunks, then builds again). Its
  tests need pgvector: start hosts with `server: await AroniaPostgres.GetVectorAsync()` (a second container,
  `docker.io/pgvector/pgvector:pg18`, `ARONIA_TEST_PGVECTOR_IMAGE` overrides) and register a fake
  `IEmbeddingGenerator<string, Embedding<float>>` (`ConceptEmbeddings`); call `VectorIndexer.RunAsync` as you would
  `SearchIndexer.RunAsync`. After a change to the generator (or the SDL writer it links), run `dotnet build-server
  shutdown` before building the model projects: the compiler server keeps the old generator loaded and the committed
  `aronia.graphql` files would not change.
