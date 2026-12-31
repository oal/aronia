// A small stand-in for an Aronia host's Query API, enough for the content layer loader: routes, resolve, entries by id
// and the change feed (a cursor is a position in a log of changed entry ids). A cursor it didn't issue is refused as the
// host refuses one (usage/badCursor).

import { createServer, type Server } from "node:http";

export interface FakePage {
  id: string;
  path: string;
  heading: string;
  /** The author's id: the page shows its name as a reference stub. */
  author?: string;
  /** The tree parent's id (the page's `sys.parent` and breadcrumbs show it). */
  parent?: string;
  /** Members-only (M20): resolving it or reading it by id answers 401 restricted, as to a visitor not signed in. */
  restricted?: boolean;
}

export class FakeCms {
  readonly pages = new Map<string, FakePage>();
  readonly authors = new Map<string, string>();
  readonly log: string[] = [];
  readonly requests: string[] = [];
  /** Route history: an old path and where it redirects now. */
  readonly redirects = new Map<string, string>();
  /** A prefix of the cursors it issues: changing it is a database reset (old cursors refused). */
  epoch = "a";
  /** Whether it knows `since=latest`; an older host refuses it as an unknown parameter (usage/badInput). */
  latestSupported = true;
  /** The reason a host that doesn't know `latest` answers (a test can make it another usage error). */
  latestErrorReason = "badInput";
  /**
   * The most entries a feed response names (besides `limit`): the host names a large event's entries over several
   * responses, its cursor resuming inside the event.
   */
  pageSize = Number.POSITIVE_INFINITY;

  put(page: FakePage): void {
    this.pages.set(page.id, page);
    this.log.push(page.id);
  }

  /**
   * Moves a page to a new path, as a parent's slug change moves its descendants: the old path redirects. With `log`,
   * the feed names the page (the host's feed names a moved parent's descendants); without, only what else is logged.
   */
  repath(id: string, path: string, log: boolean): void {
    const page = this.pages.get(id)!;
    this.redirects.set(page.path, path);
    this.pages.set(id, { ...page, path });
    if (log) this.log.push(id);
  }

  remove(id: string): void {
    this.pages.delete(id);
    this.log.push(id);
  }

  author(id: string, name: string): void {
    this.authors.set(id, name);
    this.log.push(id);
  }

  private entry(page: FakePage, select?: string | null) {
    const sys = { site: "main", version: "1", status: "published", title: page.heading, url: page.path, alternates: {}, createdAt: "", updatedAt: "", publishedAt: "", firstPublishedAt: "", parent: page.parent ?? null, requestedLocale: "en" };
    const expanded = /(?:^|,|\})author\{([^}]*)\}/.exec(select ?? "");
    const authorName = page.author ? this.authors.get(page.author) ?? null : null;
    const author = page.author
      ? expanded
        ? {
            id: page.author,
            type: "author",
            locale: "en",
            sys: { title: authorName, url: null },
            fields: Object.fromEntries(expanded[1]!.split(",").filter(Boolean).map((key) => [key, key === "name" ? authorName : null])),
          }
        : { id: page.author, type: "author", sys: { title: authorName, url: null } }
      : null;
    const body = { type: "doc", attrs: { schemaVersion: 1 }, content: [
      { type: "paragraph", content: [{ type: "text", text: `About ${page.heading}.` }] },
      { type: "codeBlock", attrs: { language: "ts" }, content: [{ type: "text", text: "let x = 1 < 2;" }] },
    ] };
    const hero = { id: "0195-image", type: "image", sys: { title: "A lake", url: null }, url: "https://cms.example.com/api/query/v1/assets/0195-image/lake.jpg?v=0123456789ab", mediaType: "image/jpeg", width: 800, height: 600, alt: "A lake", decorative: false, focalPoint: null };
    return { id: page.id, type: "landingPage", locale: "en", sys, fields: { heading: page.heading, author, body, hero } };
  }

  handle(request: Request): Response {
    const url = new URL(request.url);
    this.requests.push(url.pathname + url.search);
    const path = url.pathname.replace(/^\/api\/query\/v1/, "");
    const restricted = () => Response.json({ code: "unauthenticated", reason: "restricted", title: "Sign in to read this", status: 401, visibility: [["members"]] }, { status: 401 });
    const notFound = (reason: string) => Response.json({ code: "not_found", reason, title: "Not found", status: 404 }, { status: 404 });
    if (path === "/feed") {
      const since = url.searchParams.get("since");
      let from = 0;
      if (since === "latest") {
        if (!this.latestSupported) return Response.json({ code: "usage", reason: this.latestErrorReason, title: "Bad input", status: 400 }, { status: 400 });
        from = this.log.length;
        return Response.json({ items: [], next: `${this.epoch}${from}`, more: false });
      }
      if (since !== null) {
        const match = /^([a-z]+)(\d+)$/.exec(since);
        if (!match || match[1] !== this.epoch) return Response.json({ code: "usage", reason: "badCursor", title: "Bad cursor", status: 400 }, { status: 400 });
        from = Number(match[2]);
      }
      const room = Math.min(Number(url.searchParams.get("limit") ?? "500"), this.pageSize);
      const ids = new Set<string>();
      let at = from;
      for (; at < this.log.length; at++) {
        const id = this.log[at]!;
        if (!ids.has(id) && ids.size >= room) break;
        ids.add(id);
      }
      const items = [...ids].flatMap((id) => {
        if (this.authors.has(id)) return [{ kind: "upsert", id, type: "author", locale: "en", at: "" }];
        return [{ kind: this.pages.has(id) ? "upsert" : "remove", id, type: "landingPage", locale: "en", at: "" }];
      });
      return Response.json({ items, next: `${this.epoch}${at}`, more: at < this.log.length });
    }
    if (path === "/sites/main/routes") {
      const items = [...this.pages.values()].map((p) => ({ path: p.path, locale: "en", id: p.id, type: "landingPage", lastModified: "", alternates: {} }));
      return Response.json({ items, next: null });
    }
    if (path === "/sites/main/resolve") {
      const requested = url.searchParams.get("path") ?? "";
      const page = [...this.pages.values()].find((p) => p.path === requested);
      if (!page) {
        const location = this.redirects.get(requested);
        if (location !== undefined) return Response.json({ kind: "redirect", location, status: 301 });
        return notFound("route");
      }
      if (page.restricted) return restricted();
      const breadcrumbs: { id: string; type: string; title: string | null; url: string | null }[] = [];
      for (let up = page.parent; up !== undefined; up = this.pages.get(up)?.parent) {
        breadcrumbs.unshift({ id: up, type: "landingPage", title: this.pages.get(up)?.heading ?? null, url: this.pages.get(up)?.path ?? null });
      }
      return Response.json(
        { kind: "entry", entry: this.entry(page, url.searchParams.get("select")), route: { site: "main", locale: "en", path: page.path }, breadcrumbs, meta: { cacheTags: [`e:${page.id}`] } },
        { headers: { "Cache-Tag": `e:${page.id}` } },
      );
    }
    const byId = /^\/entries\/([^/]+)$/.exec(path);
    if (byId) {
      const id = decodeURIComponent(byId[1]!);
      const page = this.pages.get(id);
      if (page?.restricted) return restricted();
      if (page) return Response.json(this.entry(page));
      const name = this.authors.get(id);
      if (name !== undefined) return Response.json({ id, type: "author", locale: "en", sys: { title: name, url: null }, fields: { name } });
      return notFound("entry");
    }
    return notFound("route");
  }

  /** `fetch` over this CMS, for a client in the same process. */
  readonly fetch: typeof fetch = async (input, init) => this.handle(new Request(input, init));

  /** Serves it on a loopback port, for a client in another process (an Astro build). */
  async listen(): Promise<{ url: string; server: Server }> {
    const server = createServer(async (req, res) => {
      const response = this.handle(new Request(`http://localhost${req.url}`, { method: req.method ?? "GET" }));
      res.writeHead(response.status, Object.fromEntries(response.headers));
      res.end(Buffer.from(await response.arrayBuffer()));
    });
    await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
    const address = server.address();
    if (address === null || typeof address === "string") throw new Error("no port");
    return { url: `http://127.0.0.1:${address.port}`, server };
  }
}
