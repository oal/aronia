# The Razor front end

It takes part in the preview protocol too: [preview](../../packages/preview/AGENTS.md).

- The Razor front end (`src/Aronia.Razor`, M19-B, [07](../../docs/spec/07-frontend.md#the-razor-front-end-m19)): a site in static
  Razor components in the host. It only renders: reading is `Aronia.Reading` in the core, and what a template needs and the
  engine can't do is added to the engine for every API. `TemplateMap` finds templates and views by what they inherit,
  `SitePages` answers requests, `SiteEndpoints` maps them after every other endpoint. Its tests are `tests/Aronia.Razor.Tests`,
  with a site of their own (`Site/`); a project in this repository with Razor templates sets `AroniaRazorProject=true`, which
  references the package and its analyzer (`src/Aronia.Razor.Analyzers`, `ARN0034` and `ARN0035`, packed into `Aronia.Razor`; its
  tests are `SiteAnalyzerTests` in the generator tests).
- The Razor page cache ([07](../../docs/spec/07-frontend.md#the-page-cache); `PageCache`, `PageCacheFollower`; off unless
  `Aronia:PageCache:Megabytes` is set): it keeps what `Cache-Control` lets any shared cache keep and has no rule about content. What a page reads must be in
  `SiteReader.CacheTags`, and what a write changes in its event's tags, or a kept page goes stale. A page takes its ticket (`Begin`) before its first read. The follower
  only reads (`IEventLog.ReadTagsAsync`, both providers), so it is a site-only host's second loop. `PageCacheTests` call `FollowAsync` after a publish.
  It reads committed events before their order is settled, since one long transaction would hold every purge back, and moves its cursor only past settled ones: dropping a page twice does no harm.
  Headers are judged when the page is done and again once the response has started, as a session's middleware adds its cookie and `no-store` then.
  Requests that arrive while a page renders wait for it (`PageCache.Turn`; `createTagCache`'s renders in `packages/client/src/cache.ts`), and are only
  ever given what the cache kept, never the render's answer: keep it so. `PageCacheRenderTests` and `cache-renders.test.ts` hold them with barriers
  (`RenderGate`), without sleeps.
- The overlay's script that `Aronia.Razor` serves is the build of `packages/razor` (private) over `@aronia-cms/preview`, made and
  embedded by the .NET build as the admin's is. `packages/razor/test` runs the built file, so it needs `pnpm build` first.
- `tests/Aronia.Razor.Tests/Examples` is an app that uses the visitor hook, a form and page endpoints as the website documents them: change both.
