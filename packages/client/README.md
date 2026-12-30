# @aronia-cms/client

The client for [Aronia](https://github.com/oal/aronia), an open-source CMS for people and agents on .NET.
It reads the Query API (zero dependencies, `fetch`-based) typed by the module `aronia codegen` writes, and calls the
Authoring API from `@aronia-cms/client/authoring`, typed from the operation catalog's OpenAPI document. It also has
image URLs and `srcset`s, SEO helpers, the navigation tree, typed problems, revalidation webhooks, a tag-indexed page
cache, and what a site counts for the optional statistics module (`@aronia-cms/client/statistics` in the browser,
`@aronia-cms/client/collector` on the site's server).

```sh
npm install @aronia-cms/client
```

```ts
import { createClient } from "@aronia-cms/client";
import { schema, type Schema } from "./aronia.gen"; // written by `aronia codegen`

const cms = createClient<Schema>({ baseUrl: "http://localhost:5180", schema });

const page = await cms.resolve("/about");
const articles = await cms.entries("article", { limit: 10 });
```

Every response carries cache tags, so a publish can purge exactly the pages that read what changed.

A read's time limits: `timeoutMs` (default 10 000) and `retries` (default 1) apply to each attempt, and a timeout is not
retried (a static build or the Astro loader either). `createClient({ deadlineMs })`, a call's `{ deadlineMs }` or
`client.withDeadline(at)` puts one total deadline on a read or a whole page view: reads past it fail at once with a
`DeadlineError` (`unavailable`/`deadline`), and late reads fail without starting. `0` means no limit; a value too large
for a timer is capped. When a caller gives up on a shared read at its deadline, new callers
start a fresh read while those already waiting keep it. Giving up on a kept `site()`/`sites()` answer never drops the
last good answer: if the limit runs out during a refresh and a good answer is within its day, that answer is returned,
and a late answer fills the entry unless a newer read has answered. The adapters set one deadline per page view, 10 seconds by
default.

`client.forgetReads()` forgets this client's GETs in flight and makes its kept `site()`/`sites()` answers stale, so
callers after it start new reads instead of joining old ones. The last good site answer stays as the fallback for a
refresh that fails or runs out of time. The exported `forgetReads()` does that for every client made by `createClient`.
In a runtime without `WeakRef` or `FinalizationRegistry`, clients aren't registered, so the exported function doesn't
reach them: call the client's own `forgetReads()` instead. Call `forgetReads()` before `cache.purge(tags)` when you wire
`createTagCache` and `handleRevalidate` yourself; the framework adapters do it in their revalidate endpoint. Callers
already waiting on a forgotten read still get their answer.

Aronia is pre-release: APIs may change without notice before 1.0. Documentation, the specification and the source
are at [github.com/oal/aronia](https://github.com/oal/aronia). Licensed under MPL-2.0.
