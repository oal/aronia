# GraphQL

- GraphQL (`src/Aronia.GraphQL`, served since M9-B1) is a second syntax for the same engine: `GraphQLExecutor` parses and
  validates with Hot Chocolate (`HotChocolate.Language`, `HotChocolate.Validation`, `HotChocolate.Types.Mutable` for the
  SDL model; never its executor or `HotChocolate.Types`), compiles each root field to the engine call REST makes with a
  `Selection` (unchecked, a field's sub-selection sits in both `Expand` and `Nested`, as `SelectParser.Parse` leaves it),
  and projects the REST-shaped result. Rules and limits stay in the engine; a GraphQL feature that needs one adds it
  there for REST too (as per-entry-type selections, `Selection.ForEntryType`). Its tests are in
  `tests/Aronia.IntegrationTests/GraphQL` (on the sample model, `SampleContent`); `GraphQLBenchmark` (`ARONIA_PERF=1`)
  measures its overhead. The schema is written by `Sdl/SdlWriter` from the manifest's JSON;
  the same files compile into `Aronia.Generators` (netstandard2.0: no ranges, `GetValueOrDefault`, `TryAdd` or
  `string.Contains(char)` there), which emits `aronia.graphql.g.cs`, and the model build writes `aronia.graphql` beside
  `aronia.schema.json`: commit both after a model change (the starter's too: build a scratch project over its model
  file, or a generated project). Its names follow 06's naming rule; a collision is `ARN0027`. Which fields a count goes by is one rule,
  `CountableFields` (`src/Aronia.Core/Query`), compiled into the engine, the schema writer wherever it runs and the analyzer of typed reads. The endpoint is
  `GraphQLEndpoint` in `Aronia.AspNetCore` (in `QueryApi`'s list; `Aronia:GraphQL` options). Test hosts run in
  development, so ad-hoc documents and introspection are on; `Aronia:Environment=test` with
  `Aronia:Authoring:DevelopmentToken` null turns them off. A change to the limits keeps `GraphQLLimitTests`' adversarial
  set refused within its time bound; add a case for a new construct's worst input. The shape walk (`GraphQLShape`)
  counts every selection it visits, followed or not: keep every step of it a counted one, so its work stays bounded by
  `MaxSelections`.
- Trusted documents (M9-B2): `graphql.registerDocuments` lives in the core (`Operations/GraphQL`) and checks documents
  through `IGraphQLDocumentChecker`, which the host registers as the `GraphQLExecutor`; ids are the lowercase hex SHA-256
  of the exact text (`GraphQLDocumentIds`), never a normalized form. The executor keeps texts by id and parsed,
  validated documents per id and read schema hash (`Trusted`); a request with `DocumentId` skips parsing and validation
  but still coerces variables, compiles and checks the cost budget. Only ad-hoc documents are gated
  (`GraphQLEndpoint.CheckAdHoc`). Tests: `GraphQLTrustedDocumentTests`; outside development use `Aronia:Environment=test`
  as above (a token with the `admin` scope registers).
- Codegen's GraphQL outputs: the CLI compiles `src/Aronia.GraphQL/Sdl/*.cs` in as source (the CLI still references no
  Aronia assembly) and computes the introspection from that SDL (`GraphQLIntrospectionWriter`, with its own lexer,
  `GraphQLSyntax.cs`); `GraphQLDocuments` extracts documents (outside comments and quoted strings) and assembles each
  named query with its fragments. The sample's `codegen.graphql` makes plain `aronia codegen` (in `samples/`) write
  `web/src/aronia.introspection.gen.ts`, `aronia.documents.gen.ts` and `aronia.documents.json`: regenerate and commit
  them after a model change or a change to the front end's GraphQL documents (`GraphQLCodegenTests` and `codegen
  --check` fail while they are stale; the introspection snapshot is `GraphQL.Introspection.Sample` in Aronia.Cli.Tests).
  `GraphQLCommandTests` compares the introspection with the host's own; keep them equal.
- `GraphQLProperties` (property tests) is the REST/GraphQL equivalence suite: it renders one random selection in both
  syntaxes and compares the answers in a shape derived from the selection. Extend its field catalog (`LandingFields`,
  `ArticleFields`, …) when the test model or the GraphQL projection gains a kind; `ARONIA_PROPERTY_ITERATIONS=300`
  runs it longer.
