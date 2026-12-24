# One query engine behind REST and read-only GraphQL

The Query API serves REST and GraphQL from one query engine. Both compile a request into the same **query plan**:
type, filters, sort, paging, and a selection tree with reference expansion. Each plan runs as the same batched SQL
over published documents, with the same visibility check, limits and cache tags. GraphQL is read-only. All writes go
through the operation catalog on the Authoring API. This supersedes ADR 0006 (REST only). GraphQL is what many
front-end developers expect. It also composes nested, polymorphic responses (`... on Hero`) better than any REST
convention, and its tooling (gql.tada, GraphQL Codegen, fragment colocation) is mature.

GraphQL implementations fail in familiar ways, and the design removes each one:

| Common problem | Aronia answer |
|---|---|
| A second set of resolvers with its own access checks, which leaked restricted content | No hand-written resolvers. Selections compile to the shared query plan and pass through the same visibility check as REST. |
| N+1 queries and complexity limits that could be bypassed with variables | The planner batches each depth into one SQL query, and computes cost from the plan after variables are bound |
| The schema rebuilt at runtime on type changes | The GraphQL schema is generated at build time from the manifest and committed (`aronia.graphql`) |
| Responses that couldn't be cached | Persisted (trusted) operations over GET in production, `ETag`, and the same cache tags as REST |

## Considered options

- **REST + typed client only (ADR 0006):** one surface, but front-end developers expecting GraphQL get a bespoke
  `select` syntax instead.
- **GraphQL only:** familiar, but harder to cache without persisted operations, and awkward for `resolve(path)`,
  sitemaps, the change feed and assets.
- **GraphQL with writes:** mutations would duplicate the operation catalog's dry-run, changeset and confirmation
  semantics. Rejected.

## Consequences

- GraphQL ships in v1, not in the v0 dogfood cut ([12 Roadmap](../spec/12-roadmap.md)). The shared engine makes it
  purely additive.
- Hot Chocolate (MIT) parses and validates the GraphQL layer, and execution delegates to the planner. Hot Chocolate's
  executor is built around resolvers, so a spike comes first: use only its parser and validator, and have the planner
  execute the whole document.
- Both surfaces must be tested for equivalence: the same plan must give the same data through both.
- The REST `select` syntax stays, for curl, the CLI, MCP and the typed TS client.

## The M9-A spike

The spike (`src/Aronia.GraphQL`, `tests/Aronia.IntegrationTests/GraphQL`) answered the question this ADR left open: yes,
Hot Chocolate's parser and validator can sit in front of the query planner with nothing of its executor, and the
planner runs the whole document. The decision stands; this section records how, what didn't work, and the plan for M9-B.

**Packages.** `HotChocolate.Language` (the UTF-8 parser and syntax tree), `HotChocolate.Validation` (the spec's
validation rules) and `HotChocolate.Types.Mutable` (a type system model parsed from SDL: `SchemaParser.Parse(sdl)` gives
the `ISchemaDefinition` the validator takes), all 16.7.8 and MIT. They don't pull in `HotChocolate.Types` or the
execution pipeline: fourteen assemblies of about 0.9 MB together. A native AOT publish of a probe that parses an SDL
schema and validates documents with them gave no trim or AOT warnings and a 3.6 MB binary; the host isn't AOT-compiled
today and the CLI doesn't need GraphQL, so this keeps the option rather than serving a need. GraphQL-Parser (also MIT)
was the fallback had validation needed the executor; it has no validator, so we would have written the rules ourselves.

**What worked.**

- The schema is generated from the manifest: an object type per content type, a union per component list with more
  than one component type, the `Entry` interface every entry type implements, a connection per listable type with
  `where` and `sort` inputs holding only `[Filterable]` and `[Sortable]` fields (and the system fields REST filters
  and sorts on), a field per singleton type, `resolve` returning `EntryRoute | Redirect`, and `entry`. Generating and
  parsing the sample's (about 10 000 characters) takes 0.5 ms.
- A validated document compiles, per root field, to the request REST makes (`resolve`, an entry by id, a listing, a
  singleton) with the engine's own `Selection` built from the selection set: fields, named and inline fragments on
  unions and interfaces, aliases (merged for the plan, kept apart in the response), variables, `__typename`,
  `@skip`/`@include`. The engine checks, plans, batches and shapes it exactly as REST's `select`; its REST-shaped result
  is projected into `data` by the same selection set; problems become GraphQL errors with the root field's path and the
  problem's code, reason and hint in `extensions`; `extensions.cacheTags` is the union of the root fields' tags, with
  the same budget.
- The ArticlePage query returns the same data and the same cache tags as REST `resolve` with the equivalent `select`,
  and the compiled plan, printed as `select` text, given to REST, returns what the hand-written `select` returns.
  Selecting only what a stub carries (`id`, `sys { title url }`, and an asset's file fields) keeps a reference a stub,
  as REST does, so it adds no tag.
- Limits are the plan's, after variables are bound: page size (`first`), filters (`where`) and expansion depth are the
  engine's checks, `@include`/`@skip` are evaluated before compiling, and a document runs at most ten root fields (a
  batch's count), so aliases can't multiply work.
- The one engine change was per-entry-type selections: `Selection.ForEntryType` (`... on Article { heading }`, which in
  REST's syntax is `...article{heading}` at an entry's level) for resolve, entries by id, and references to several
  types (the shaper picks a referenced entry's by its type). The engine also takes a parsed `Selection` beside `select`
  text.
- Cost: about 46 µs at the median for parse, validation, binding and compiling the ArticlePage document, on a 2.3 ms
  request; end to end, within noise of REST ([docs/perf/m9-graphql.md](../perf/m9-graphql.md)).

**What didn't, and what M9-B must do about it.**

- Hot Chocolate's validator has no rules until they're added (`AddDocumentRules()`, `AddOperationRules()` and the rest);
  its SDL model has no built-in directives (the schema declares `@skip` and `@include`) and no introspection types
  (`__schema` and `__type` fail validation). Introspection needs answering from the generated schema (in development),
  or front ends read the committed SDL.
- Going through `select` text would have hit `SelectParser`'s nesting cap (fragments add levels), so the compiled
  `Selection` goes to the engine as it is; the text form stays for logs and the plan's identity.
- The manifest records a reference's target types but not the C# interface behind `Ref<IInterface>`, so a reference to
  several types returns `Entry`, not a named interface with the shared fields. M9-B records interfaces (name and
  fields) in the manifest.
- Names collide: the built-in `redirect` content type and `resolve`'s `Redirect`. The spike suffixes a content type
  whose name the schema uses (`RedirectEntry`); M9-B fixes the reserved names and the rule.
- REST's listing cursor is per page, so connections carry `nodes` and `pageInfo { endCursor hasNextPage }`, not Relay's
  `edges { cursor }`; per-item cursors are possible (each item's keyset values are known) if codegen tools need them.
- Hot Chocolate checks documents, not variable values: the spike binds variables and leaves their types to the engine's
  parameter checks. M9-B coerces them against their declared types over the SDL model, with error locations.
- Per-type selections on roots that return several types at once (`tree`, `search`, a listing of several types) aren't
  done: the shaper can pick per entry, but the engine's check takes one queried type.
- The projection from REST's shape is a second piece of code that must follow every change to REST's shapes; the
  equivalence tests are what keep them together.

**Spike quality.** `Aronia.GraphQL` is a sound base for M9-B and stays (not packed): the schema generator, the executor's
compile and projection. Its variable coercion, runtime error locations, the missing roots and the missing endpoint are
spike quality; nothing serves `/api/query/v1/graphql` yet.

**The plan for M9-B.**

1. Generate the schema at build time and commit it as `aronia.graphql` beside `aronia.schema.json` (the model build, as
   for the manifest; a stale one fails CI), with interfaces from the manifest, the reserved-name rule, descriptions,
   and `@deprecated` on renamed fields' earlier keys while `[RenamedFrom]` stays.
2. Root fields: `resolve`, `entry`, a listing per type and `entries(types:)` across types, `tree`, `singleton` (per
   type), `search`; per-type selections wherever a root returns several types.
3. `GET`/`POST /api/query/v1/graphql`, in the Query API's endpoint list (OpenAPI), with REST's response headers: the same
   `ETag`, `Cache-Control`, `Vary` and cache-tag header, `extensions.cacheTags`, and `private, no-store` with a preview
   token (a preview stack is a read scope like any other; nothing else changes).
4. Trusted documents by default in production: `GET …/graphql?id=<sha256>&variables=…` names a document registered at
   build time by the front end's codegen (a manifest of hashes the host loads); ad-hoc documents in development, and
   with a read token where the site allows them. A trusted document is parsed, validated and compiled once per schema
   and cached by id.
5. Limits from the plan after binding: root fields, expansion depth, page size, aliases and selection size, a document
   length cap, and a cost budget (page sizes times expansions) across root fields.
6. Equivalence tests as properties: random selections drawn from the manifest, run as REST `select` and as GraphQL, the
   same data and tags, over published state and preview stacks (beside `QueryProperties`).
7. Front-end codegen: `aronia codegen` emits the schema for gql.tada or GraphQL Codegen and the trusted-document
   manifest; `@aronia-cms/client` gets a `graphql` call that sends ids.
8. Introspection in development only, answered from the generated schema.

**Risks.** Hot Chocolate's APIs move between majors (16's validator builder differs from 15's): pin the version and keep
it behind `GraphQLExecutor`, whose parser use is small. Its SDL model is built for Fusion's composition, so it is less
travelled as a validation schema (the missing built-in directives showed that). Validation allocates per document,
which trusted documents avoid. Every listable type adds `Where`, `Sort` and `Connection` types, so large models make
large schemas. And the REST-to-GraphQL projection drifts unless the equivalence properties run on every change.

## As built (M9-B1)

Plan steps 1, 2, 3, 5 and 8 are done, with variable coercion; trusted documents (4), codegen and the client (7) and the
equivalence properties (6) are M9-B2 ([below](#as-built-m9-b2)). What was decided on the way, and why:

- **One schema writer for the build and the host.** The SDL is written from the manifest's JSON by a small writer
  (`src/Aronia.GraphQL/Sdl`, with its own JSON reader) compiled into both `Aronia.GraphQL` and the netstandard2.0 model
  generator, which emits it as a constant the build target copies to `aronia.graphql` (verified like the manifest).
  Two writers kept equal by a test, or the host reading the committed file and recomputing its names, were the
  alternatives; one writer means the committed file is the served schema by construction (a test checks it anyway).
  The manifest records interfaces (`interfaces[]`, `fields[].interface`) so the writer needs nothing but the manifest.
- **Names** are taken in a fixed order (the schema's own, content types, enums, objects, interfaces, then derived
  names and root fields): a content type, enum, object or interface whose name is taken gets a suffix (or keeps its
  `I`); a derived name or root field that would name two things fails the build (`ARN0027`). Suffixing derived names
  too would have kept every model building, at the price of names nobody can predict.
- **A component interface is a union**, an entry interface an interface with the fields every implementer shares in
  the same GraphQL type (a component field's per-owner union, say, isn't shared).
- **The engine checks per-type selections on queries of several types** by giving each type its own checked selection
  (the shared fields it has and its fragment); the shaper picks one per entry. REST's `select` takes the same, and a
  fragment for a type the query can never return is `badSelect` (it was dropped before).
- **Media type and statuses:** `application/graphql-response+json` (400 for a request that ran nothing) unless only
  `application/json` is accepted (then 200), per GraphQL over HTTP after its watershed; a token that isn't valid is a
  401 and the ad-hoc gate a 403, both in GraphQL's error shape.
- **Limits in three places:** before parsing (length) and while parsing (Hot Chocolate's token, node, field,
  directive and recursion caps), in one linear walk before validation (aliases, selections with fragments expanded,
  depth: it stops at the first cap, so a fragment bomb costs no more than the cap, and Hot Chocolate's merge-comparison
  and fragment-visit caps then bound its own quadratic rules), and after variables bind (root fields, the engine's page
  size and expansion depth, and the cost budget: entries a root may return times what each expands, a list of
  references counting ten; the engine's since, one for REST, a batch and GraphQL, [06](../spec/06-api.md#the-cost-budget)). A timed adversarial set holds them.
- **Introspection** is answered from the generated schema's syntax tree (Hot Chocolate's mutable model has no
  introspection types, and its validator then rejects `__schema`), in a document of its own and in development only.
- **Ad-hoc documents** run in development, and elsewhere only with a read or preview token on a site that enables them,
  until trusted documents arrive; `Aronia.GraphQL` is packed and part of the Query API (no opt-in).

## As built (M9-B2)

Plan steps 4 (trusted documents), 6 (the equivalence properties) and 7 (codegen and the client) are done, and with them
M9. What was decided on the way, and why:

- **Documents are registered through an operation, not loaded from a file the host ships with.** The host and a front
  end deploy separately, so a manifest baked into the host would tie every front-end release to a host release.
  `graphql.registerDocuments` is in the catalog (one definition: HTTP, the CLI's `aronia graphql register`, any client),
  needs `graphql.register` under the `admin` scope (a front end's CI gets a service client with a role holding only
  that), checks each document as a request's is (parse, the shape limits, validation, queries only; one that fails
  refuses the call) and stores it in Postgres. Registration is append-only and idempotent: a document never changes, so
  an older front end still being served keeps working, and running the deploy step twice is harmless. The domain core
  checks documents through `IGraphQLDocumentChecker`, which `Aronia.GraphQL`'s executor implements, so the core takes
  no GraphQL parser.
- **The id is the SHA-256 of the exact text,** lowercase hex, nothing normalized. Normalizing (whitespace, printing)
  would need the same printer in the CLI, the host and every client; hashing the text needs none, and it is the id
  GraphQL Codegen's and gql.tada's persisted-document manifests already use, so their manifests register as they are.
  The request follows the GraphQL-over-HTTP persisted documents proposal (`documentId`, `sha256:` prefix accepted; GET
  takes `id` as the spec names it) and Apollo's `extensions.persistedQuery.sha256Hash`.
- **Checked once per schema, not frozen at registration.** The host keeps a registered document's text by id and its
  parsed, validated syntax tree per id and read schema hash; a schema plan that changes the schema makes the next request
  check it again. One the change broke is refused (`badDocument`) and `graphql.listDocuments` reports it invalid,
  rather than registration pretending to guarantee a future it can't. Variables bind and the plan compiles per request
  (they depend on the variables); that is the cheap part (the spike measured about 46 µs for the whole of it).
- **Codegen finds documents by operation name, and the client looks them up the same way.** gql.tada's documents carry
  no source text at runtime (its fragments are definitions appended to the operation), so the client can't hash what it
  would send. Codegen extracts the documents from the sources instead (`graphql(`…`)`, `gql`, `.graphql` files: each
  named query with the fragments it uses), writes their ids and texts as `aronia.documents.gen.ts`, and the client finds
  an operation's entry by its name (unique names are required; codegen refuses duplicates). A document that carries its
  own id (gql.tada's `graphql.persisted`, GraphQL Codegen's `__meta__.hash`) is sent with it. The typed interface the
  client takes is `__apiType` (`DocumentDecoration`), which both tools emit, so `@aronia-cms/client` depends on neither.
- **The introspection is computed in the CLI from the shared schema writer.** gql.tada needs an introspection result
  as a type; the CLI compiles the schema writer in as source (as the model's source generator does) and reads the SDL
  it writes with its own small GraphQL lexer, so the CLI stays protocol-only and AOT-safe. A test compares it with the
  host's own introspection, type for type.
- **An unknown id falls back to the text once, in the client.** As automatic persisted queries do: a development host
  that hasn't been sent the documents still runs them, and a production host refuses the ad-hoc text (`adHocDocumentsOff`),
  so the fallback never widens what production runs.
- **The equivalence properties render one random selection in both syntaxes and compare them in a common shape** that
  the test derives from the selection, rather than reusing the executor's projection (which is what is under test).
  They found one engine bug: a `where` number built by a caller (GraphQL's coerced `Int`) rather than parsed from JSON
  was refused.
- **The M9-B1 verification's fixes** made the shape walk count every selection it visits, so its work is bounded by the
  cap whatever the document (a spread to nowhere counted too), and put the `where` term cap and the Query API's body
  cap in the engine and the endpoints, shared by REST, batch and GraphQL.
