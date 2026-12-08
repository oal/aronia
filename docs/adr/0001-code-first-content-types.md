# Content types are C# code, with a committed manifest

Content types are defined as C# records in the project's repository. A source generator emits a registry,
serializers and validators, and the build writes a committed `aronia.schema.json` manifest. The database records
which manifests it has applied and never holds the model itself. We chose this because database-defined
schemas give weak types (optional everything), typegen that needs a running server, and models versioned as fixture
dumps. Code-first types are right in principle, but a silent sync at startup is not: it leaves orphans and drift on
shared databases, and tools need a source scanner just to learn the model.

## Considered options

- **Database-defined via API/admin:** flexible for editors, weak typing and reviewability.
- **Language-neutral schema files (TS/YAML):** good for TS-first teams, but the back end becomes the second-class
  citizen of a .NET product.
- **Hybrid code + runtime types:** two sources of truth. Rejected for v1.

## Consequences

- Model changes go through PRs, and the schema plan (diff of manifests) is the migration.
- Front ends in other repositories consume the manifest, not the C# code.
- Editors can't create content types at runtime. That is a deliberate non-goal.
- Types are declared with `[Page("…")]`, `[Entry("…")]` and `[Component("…")]` on interfaces. (A single `[ContentType]` attribute would
  not tell pages, entries and components apart.) The only strings are persistent keys and rename hints. Every
  reference to another type, field, permission or route segment is a C# symbol: generic attributes
  (`[ChildTypes<…>]`, `[AllowComponents<…>]`, `[RequiresPermission<…>]`), the typed route builder and the typed plan
  builder.
