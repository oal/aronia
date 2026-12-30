# .NET source

- A host publish is portable unless it names its platform: `-p:PublishFor=linux-x64` (restore and publish both) sets
  `RuntimeIdentifier` in the host's project and compiles ahead with ReadyToRun, and the output runs only there (musl and arm64 are
  other platforms) ([02](../docs/spec/02-architecture.md#starting-faster-readytorun), [numbers](../docs/perf/v1.md#readytorun)). The samples'
  lock files have `linux-x64` and `linux-arm64` sections, so their hosts list both in `RuntimeIdentifiers` (another platform in a
  locked restore must be listed too) and turn runtime pack downloads off without a platform. The template lists none, so a plain
  restore there is as before. A change to these lines is a change to the three projects. `-r` on the command line reaches the
  referenced projects and rewrites their lock files: don't commit that.
- Restore uses nuget.org only (`DisableImplicitLibraryPacksFolder`): a source-built SDK (Fedora's, for one) carries `library-packs` copies of
  `Microsoft.NET.ILLink.Tasks`/`Microsoft.DotNet.ILCompiler` that hash differently, which
  breaks a locked restore. Their versions follow the SDK's runtime, the same in CI; after an SDK
  update, restore with `--force-evaluate` (and `-p:PublishAot=true` on `src/Aronia.Cli` for its AOT lock file).
- A model project that uses `JsonElement` on purpose silences `ARN0023` with `NoWarn` (generator diagnostics ignore
  `#pragma`).
- Never recurse over parents, children, references or terms: content decides how many levels there are, and a stack overflow ends the host. Climb with a loop (and one read for the whole way
  up, not one per level), then work back down.
- A regex that validates a whole value ends in `\z`, never `$`, which in .NET also matches before a final newline (`"main\n"`). A pattern written with `$` by
  others or for JavaScript too (`[Pattern]`, an input schema's `pattern`) is matched through `PatternEnd` (a text that ends with a newline must match with another after it too). `TrailingNewlineTests` check the surfaces.
- JSON from a request is parsed with `RequestJson.Parse` (`src/Aronia.Core/Json`), never `JsonNode.Parse`, which takes bytes that aren't UTF-8, half a surrogate
  pair and a property given twice and throws when they are first read (a 500). Stored JSON keeps `JsonNode.Parse`. `MalformedJsonTests` check the surfaces.
- A URL that a request or a visitor sends is parsed with `RequestUrl.TryParse` (`src/Aronia.Core/Content`), never `Uri.TryCreate`, which throws on a few malformed ones
  (or later, when their host is read). `RequestUrlTests` hold it.
- A headless host publishes as native AOT, as an opt-in ([02](../docs/spec/02-architecture.md#native-aot)): its packages set `IsAotCompatible`
  (a new one does too), so write `jsonArray.Add((JsonNode)value)`, bind configuration with `EnableConfigurationBindingGenerator`
  and map endpoints with a `RequestDelegate` (route values from `HttpContext`). The analyzers miss a `JsonArray` collection
  expression (`[obj.ToJson()]`; use `new JsonArray(…)`); the `AotJsonTests` find that in the compiled assemblies, and the publish does. `scripts/e2e-aot.sh` is the proof: the sample host
  published with `-p:ExampleAot=true` (`PublishAot` can't be global in this repository), checked on its own (ports 55451 and 5202,
  `ARONIA_E2E_AOT_*`), then under `e2e-mcp.sh` and `e2e-admin.sh`, which run a published host named by `ARONIA_E2E_HOST_BINARY`
  (`ARONIA_E2E_AOT_ADMIN=0` skips the browser, as `--full` and `--all` do; the gate's nightly run has it). `Aronia.Razor` and `Aronia.EntityFrameworkCore` are left out on purpose.
- After a change to the generator (or the SDL writer it links), run `dotnet build-server
  shutdown` before building the model projects: the compiler server keeps the old generator loaded and the committed
  `aronia.graphql` files would not change.
- Field defaults in `Aronia.Generators` trust only an auto accessor or a body that assigns `value` unchanged to the field or `base.X`. Any other `get`, `set` or `init` body makes the default unreadable (`FieldDefaults.Resolve`), and a constructor assignment through a non-identity setter never matches (`FieldDefaults.Matches`). Don't evaluate accessor bodies.
