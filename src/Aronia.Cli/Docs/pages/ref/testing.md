# Aronia.Testing

Parameters, host members, database environment variables, and sign-in helpers for AroniaTestHost.

> **At a glance**
>
> `Aronia.Testing` starts an in-process test host per test against a real database and a fake clock. See [Test your site](/docs/how-to/testing) for usage examples.
>
> - `StartAsync<TModel>` accepts `configure`, `start`, `configuration`, `listen`, `server`, and `contentRoot` ([StartAsync parameters](/docs/ref/testing#startasync-parameters)).
> - The host exposes Authoring and Query clients, `ExecuteAsync`, `ExecuteConfirmedAsync`, `Clock`, `Services`, `ConnectionString`, `CreateHandler()`, and `RemoteAddress` ([Host members](/docs/ref/testing#host-members)).
> - PostgreSQL runs in a shared container with one template database per content model and a cloned database per test unless you set `ARONIA_TEST_POSTGRES` or switch to SQLite ([How PostgreSQL is provided](/docs/ref/testing#how-postgresql-is-provided)).
> - `FakeOidcProvider`, `SoftwarePasskey`, and `SignInBrowser` cover authentication in tests ([Test sign-in](/docs/ref/testing#test-sign-in)).

`Aronia.Testing` runs .NET integration tests in-process against a real database and a fake clock. For step-by-step test examples, see [Test your site](/docs/how-to/testing).

## StartAsync parameters

`StartAsync<TModel>` adds the content model automatically. Its `configure` callback registers everything else the test needs, such as sites, `AddRazorSite<App>()`, event handlers, and jobs.

| Parameter | Default | What it does |
| --- | --- | --- |
| `configure` | (required) | Registers sites and anything else on the `AroniaBuilder`. |
| `start` | `2027-03-01T09:00:00Z` (`AroniaTestHost.DefaultStart`) | Where the fake clock starts. |
| `configuration` | none | Extra configuration keys, such as `["Aronia:Roles"] = "web,worker"`. |
| `listen` | `false` | Listens on a real loopback port (`host.Address`) instead of serving in memory, for clients in other processes such as the CLI. |
| `server` | the shared server | The PostgreSQL server to create the database on. Pass `await AroniaPostgres.GetVectorAsync()` for vector search. A test that names a server runs on PostgreSQL even after `AroniaSqlite.UseInTests()`. |
| `contentRoot` | the test's own folder | The folder whose appsettings files the host reads. |

The test host validates `Aronia:Sites:{id}` settings like a real host, except that it ignores site addresses from appsettings files for sites the test does not register. This lets a referenced host project copy its `appsettings.Development.json` to the test output without breaking tests that serve a different site. Sites named in the test's own `configuration` argument are still rejected if unregistered, so typos there fail the test.

## Host members

The host runs with `Aronia:Environment` set to `development` and provides these members:

| Member | Description |
| --- | --- |
| `Authoring` | An Authoring API client signed in as the local developer (through a development token). `CreateAuthoringClient(token)` creates one with another bearer token, or none when given `null`. |
| `Query` | An anonymous Query API client. |
| `Address` | The host's real loopback address when started with `listen: true`, or `null` otherwise. |
| `ExecuteAsync(operation)` | Runs an operation through the executor as the local developer. |
| `ExecuteConfirmedAsync(operation)` | Runs an operation as the local developer, confirming it with its dry run's token as a user would. |
| `CreateAsync(value, ...)` | Creates an entry from a typed value through the executor. |
| `PublishAsync(entry)` | Publishes an entry's shared draft through the executor. |
| `Plan(title)` | A typed plan builder over the host's content model. |
| `ApplyAsync(plan)` | Applies a plan through `plans.apply`, publishing when the plan says so. |
| `Clock` | The fake clock every timestamp comes from. |
| `Services` | The host's service provider. |
| `Executor` | The host's `OperationExecutor`. |
| `Actor` | The local developer actor `ExecuteAsync` runs as. |
| `ConnectionString` | The connection string for the test's own database. |
| `CreateHandler()` | Returns an `HttpMessageHandler` for a custom `HttpClient`, such as a visitor's. |
| `RemoteAddress` | The address requests appear to come from (loopback by default). |
| `RestartAsync()` | Stops this host and starts a new one over the same database and clock. |
| `WaitForEventsAsync()` | Waits until every event committed so far is readable by event consumers. |

## How PostgreSQL is provided

Tests do not require a manually started database. `Aronia.Testing` manages PostgreSQL in three steps:

1. **One server per test run.** On first use, it starts a `docker.io/library/postgres:18` container through Testcontainers, tuned for tests (`fsync`, `synchronous_commit`, and `full_page_writes` off), shared by every test in the process.
2. **A template database per content model.** Startup runs migrations and applies the model's schema plan to this template once per test run for each manifest hash. Because the template is keyed by the model alone, tests with different `configure` callbacks (such as different sites) share the template built by the first test. Keep `configure` deterministic.
3. **A cloned database per test.** Each `StartAsync` clones the template (`CREATE DATABASE ... TEMPLATE`), which takes milliseconds. Tests run in parallel with no shared state, and disposing the host drops its database.

Environment variables override container startup and timeouts:

| Variable | Effect |
| --- | --- |
| `ARONIA_TEST_POSTGRES` | Connection string to a PostgreSQL server you run (as a superuser), used instead of the container. |
| `ARONIA_TEST_POSTGRES_IMAGE` | Custom image for the container (default `docker.io/library/postgres:18`). |
| `ARONIA_TEST_PGVECTOR` | Connection string to a PostgreSQL server with pgvector you run, for vector search tests. |
| `ARONIA_TEST_PGVECTOR_IMAGE` | Custom pgvector image (default `docker.io/pgvector/pgvector:pg18`). |
| `ARONIA_TEST_HOST_NETWORK` | `1` or `true` enables host-network mode. Any other non-empty value disables it. Unset or empty falls back to Podman-socket detection on Linux. |
| `ARONIA_TEST_LOG` | File where test hosts append their warnings and errors, useful for diagnosing a test `500`. |
| `ARONIA_TEST_START_TIMEOUT` | Seconds to wait for a test server or container to start, retries included (default `180`, at most 49 days). |

The pgvector server is a second shared server, started only when a test requests `server: await AroniaPostgres.GetVectorAsync()`. The default shared server remains plain PostgreSQL.

Starting a test server has a 3-minute timeout, retries included. When it times out, the failure message names what was started and lists recovery options: `TESTCONTAINERS_RYUK_DISABLED=true`, `ARONIA_TEST_POSTGRES` or `ARONIA_TEST_PGVECTOR` with your own server, and `log_driver = "k8s-file"` under `[containers]` in `containers.conf` on Podman. After one shared server start times out, other tests waiting for that server fail immediately with the same message instead of waiting again.

### Podman

With no `DOCKER_HOST` and no `/var/run/docker.sock`, `Aronia.Testing` uses the rootless Podman socket at `$XDG_RUNTIME_DIR/podman/podman.sock` (when it exists) and sets `DOCKER_HOST` to it. With that socket, unless `ARONIA_TEST_HOST_NETWORK` says otherwise, the container runs on the host's network and listens on a free port on `127.0.0.1`, because rootless Podman's published ports stall mid-sized query results for about 40 ms. Testcontainers' reaper (Ryuk) works with rootless Podman. If it misbehaves on a machine, set `TESTCONTAINERS_RYUK_DISABLED=true`. The shared server is still removed when the test process exits.

If a container start hangs, the 3-minute limit fails the test and lists the recovery options. Besides `TESTCONTAINERS_RYUK_DISABLED=true`, you can run your own PostgreSQL server with `ARONIA_TEST_POSTGRES` (and `ARONIA_TEST_PGVECTOR` for the pgvector server), or set `log_driver = "k8s-file"` under `[containers]` in `containers.conf` and restart Podman's service. Raise the limit with `ARONIA_TEST_START_TIMEOUT` when the first start has to download the images.

If your tests start their own containers, call `ContainerRuntime.Configure()` first so they find Podman the same way.

## Test sign-in

`Aronia.Testing` includes local helpers for testing sign-in:

- `FakeOidcProvider.StartAsync()` runs a small [OpenID Connect provider](/docs/how-to/sso) on a loopback port that signs its `User` (a `FakeOidcUser`) in immediately. Pass its `HostConfiguration` (for `Aronia:Identity:Oidc`) or `ProviderConfiguration(name)` (for `Aronia:Identity:Providers:{name}`) as the host's configuration. `FakeOidcUser.Claims` adds ID token claims, such as groups for role mapping.
- `SoftwarePasskey` is a software WebAuthn authenticator that lets the host run the real passkey ceremony.
- `SignInBrowser` drives the sign-in pages with a passkey using `RegisterPasskeyAsync(link)` from an invitation or recovery link, `AuthorizeAsync(...)` through sign-in and consent, `PasswordSignInAsync`, `StepUpAsync`, and `ApproveDeviceAsync`. It talks to a real address, so start the host with `listen: true`.

Source: https://getaronia.com/docs/ref/testing
