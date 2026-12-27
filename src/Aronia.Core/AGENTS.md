# The domain core

- A path and a page's depth have limits (`RoutePaths.MaxBytes`, `MaxDepth`), since both are indexed: publishing refuses what goes beyond them (`Routing`), a draft route is written
  as none (`DraftProjection.Bounded`), and creates and moves ask the layer's depth (`GetTreeDepthAsync`, `IsTreeDeeperAsync`). What stores a path in a new way goes through one of these (`PathLimitTests`).
  What is beyond a limit already is refused only when a change takes it further (`FutureState.WasPathAsync`, `WasDepthAsync`), and a schema plan never refuses (`FutureState.Reroutes`): `DeepTreeTests`
  put such a tree in the database and predict each random move and rename. The property suites' trees and paths stay far below both limits.
- Rate limits (M10-A): the limiter is the core's `RateLimiter` (`Aronia:RateLimits`, per process); a surface names its
  policy with `RequireRateLimit(policy)` on its endpoints (a group's, then an endpoint's own; the counting wraps the
  request delegate in a finally convention, so it runs before the endpoint's own wrappers, MCP's authentication
  included). A new surface (or a module's endpoints) picks a policy the same way; never count inside a handler. Test
  hosts run in development, where limits are off: set `Aronia:RateLimits:Enabled=true` and a non-loopback
  `RemoteAddress` (loopback is exempt in development unless the request carries forwarding headers) to exercise
  them (`RateLimitTests`, `M10BFixTests`). A token counts against its actor only on a policy whose API accepts it
  (`RateLimiting.Keys`; read and preview tokens as themselves); anything else counts against its network and its prefix
  (an IPv4 /24, an IPv6 /48). The request's counted keys reach the engine as `ReadScope.RateKeys` (the `search` policy
  for new query embeddings). The per-flow security throttles (`HitThrottleAsync`) stay in Postgres; key any per-IP one
  on `ClientNetwork.Of(ip)` (an IPv6 /64).
- Restored mode (M10-B): `EnvironmentState` (a startup task) stamps a database with the host's environment name and
  kind; anything that goes out (jobs, webhooks, email, embedding calls, blob fall-through) asks
  `AllowsOutboundAsync`/`OutboundAllowed` first; add that check to any new outbound path. Test hosts stamp their own
  clone (templates are made without a `HostInfo`); simulate a restore by changing `aronia.environment` and calling
  `RestartAsync` (`RestoredModeTests`). Every Production host started over a development database (as `e2e-m1.sh`
  does) reports `restoredOutboundOn` and keeps working.
- The applied model while a host runs ([02](../../docs/spec/02-architecture.md#hosts-on-an-older-model)): `SchemaFollower` (`Hosting/`, driven by `SchemaFollowService` on every host
  over storage that `IsShared`; tests call `FollowAsync`) puts a new `SchemaView` in the `SchemaRegistry`. A view and the `ContentSchema` in it **never
  change** once they are there: attach a history or follow a model on a copy (`ContentSchema.With`), then swap. Whatever reads more than one thing of the
  registry takes `registry.View` once; a read's is pinned on its scope (`ReadScope.View`, `scope.Schema`), an operation's on its context (`ctx.Schema`),
  and a batch, a GraphQL request and a `SiteReader` give all their reads the same one. A cache of something worked out from a schema is keyed by it
  (`SiteReaders.ModelOf`). A new worker loop takes new work only while `SchemaRegistry.AcceptsWork`, and leaves what it holds for another host when that
  ends; what it makes for every host from documents goes by `SchemaView.StoredSchema`. `RunningHostTests` (two hosts with two models) and `OlderSiteHostTests` hold it.
- An event's `tx_id` is its server's. After a restore on another one, `MovedEventLog` (in the migrator, at startup) numbers the log again
  ([ADR 0022](../../docs/adr/0022-event-consumers-read-in-transaction-order.md#another-servers-ids-413)). A new column that stores a transaction id or an event cursor joins its statement, and a
  cursor given to someone outside is checked with `IEventLog.KnowsAsync` when it comes back. `MovedServerTests` move a real dump between two servers.
- The local developer is development-only, completely: no token it has, made or made through its credentials (stamped
  `localDeveloper`), nor a service client it registered, signs in outside development, and `StoredActors` refuses its
  stored work there (`LocalDeveloperCredentials`; `LocalDeveloperSweep` voids its approvals at startup). A test on a
  host outside development makes its credentials as a user granted in `Aronia:Access:Grants` (`Actor.ForUser`, or
  `AroniaBootstrap.IssueUserTokenAsync`); `host.ExecuteAsync` (the local developer passed straight to the executor) still
  works for setup, but its tokens don't.
- A site-only host (`Aronia:Roles=site`) writes nothing: `SchemaFollower` replaces migration and schema plans, and
  `SchemaFollowService` is its only loop, beside the page cache's follower where that is on (it only reads). A new background loop must not run there, and a startup task that readers need overrides
  `RunSiteOnlyAsync` without writing. Its database user may have `SELECT` alone: a read path that records something skips that there
  (`HostInfo.SiteOnly`, as `AssetServer` and `TokenAuthenticator` do), and a system key readers need joins `SystemKeys.Shared`, which the
  CMS's host makes at startup. `SiteOnlyDatabaseTests` run one as such a user; add a new read path there. Tests start one with
  `host.StartReplicaAsync(...)`; the local developer signs in at `localhost` only, so tests with two host names give the CMS that one.
- Input field names go by `FieldSchema.GoesBy`, not only the current key. Resolve them with `IFieldSet.FindInput` and
  `FieldSchema.TryInput` in writes, plans, restores, conflict resolutions, keyed singletons and Query API filters, sorts,
  counts and selections; `FindField` alone misses `[RenamedFrom]` and key-history names, nested object and component keys
  included (`RenamedFieldInputTests`).
