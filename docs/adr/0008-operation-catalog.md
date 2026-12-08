# One operation catalog projects every management surface

Every management action is defined once in C# as an operation: input and output records, effect, scope,
idempotency and error reasons. One executor runs them all (authorization, transaction, dry run, idempotency,
events). HTTP endpoints, OpenAPI, the TS authoring SDK, CLI commands and MCP tools are generated from or mapped
onto the catalog. Generating an SDK from one schema and testing that docs match the code pay off, while parallel shapes (handlers,
swagger types, AI tools, CLI) drift apart.

## Consequences

- A rule enforced for one surface is enforced for all of them.
- Module operations appear in the API, CLI and MCP automatically.
- Curated CLI verbs and MCP tools are thin layers over operations. Rules are never re-implemented in them.
