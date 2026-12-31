// A stand-in for an Aronia host with a contact form, for the forms fixture site and its unit tests: the Query API's
// site, resolve and preview check, and the forms submit endpoint. It records every submission it receives.
import { createServer, type Server } from "node:http";
import { FORM } from "./forms-fixture/src/form.js";

export const PREVIEW_TOKEN = "arp_abcdefghijklmnop";

export interface RecordedSubmission {
  url: string;
  headers: Headers;
  body: Record<string, unknown>;
}

export class FormsFakeCms {
  readonly submissions: RecordedSubmission[] = [];
  readonly requests: string[] = [];
  /** The answer to the preview check; 503 makes "a preview that can't be checked". */
  previewStatus = 200;
  /** Whether the site read succeeds (false for a stopped CMS). */
  down = false;
  /** Replaces the submit endpoint's answer; the body has already been read and recorded. */
  submitHandler: ((request: Request, body: Record<string, unknown>) => Response | Promise<Response>) | null = null;
  /** The site's public origin, when the site runs on one (the built fixture names its localhost:port). */
  origin: string | null = null;
  /** Whether a missing required topic is a problem (the browser test uses it to check a choice group's error). */
  requireTopic = false;

  private site() {
    return {
      id: "main",
      locales: ["en"],
      defaultLocale: "en",
      urlStrategy: "localePrefixExceptDefault",
      origin: this.origin,
      origins: this.origin === null ? {} : { en: this.origin },
      indexable: false,
      meta: { cacheTags: [] },
    };
  }

  async handle(request: Request): Promise<Response> {
    this.requests.push(`${request.method} ${new URL(request.url).pathname}${new URL(request.url).search}`);
    if (this.down) return Response.json({ title: "Down", status: 503 }, { status: 503 });
    const url = new URL(request.url);
    const path = url.pathname;
    if (path === "/api/query/v1/preview") {
      if (this.previewStatus !== 200) return new Response("unavailable", { status: this.previewStatus });
      if (request.headers.get("authorization") === `Bearer ${PREVIEW_TOKEN}`) {
        return Response.json({ kind: "preview", site: "main", changesets: [], shared: true, expiresAt: null });
      }
      return Response.json({ code: "unauthenticated", reason: "invalidToken", title: "No", status: 401 }, { status: 401 });
    }
    if (path === "/api/query/v1/sites/main" || path === "/api/query/v1/sites") {
      return Response.json(path === "/api/query/v1/sites" ? { items: [this.site()], meta: { cacheTags: [] } } : this.site());
    }
    if (path === "/api/query/v1/sites/main/resolve") {
      const page = url.searchParams.get("path") ?? "";
      if (page !== "/contact") {
        return Response.json({ code: "not_found", reason: "route", title: "Not found", status: 404 }, { status: 404, headers: { "Cache-Tag": "r:main:en" } });
      }
      return Response.json(
        {
          kind: "entry",
          entry: {
            id: "0195-contact",
            type: "landingPage",
            locale: "en",
            sys: {
              site: "main", version: "1", status: "published", title: "Contact us", url: "/contact", alternates: {},
              createdAt: "", updatedAt: "", publishedAt: "", firstPublishedAt: "", parent: null, requestedLocale: "en",
            },
            fields: { heading: "Contact us", form: FORM },
          },
          route: { site: "main", locale: "en", path: "/contact" },
          breadcrumbs: [],
          meta: { cacheTags: ["r:main:en", "e:0195-contact"] },
        },
        { headers: { "Cache-Tag": "r:main:en,e:0195-contact" } },
      );
    }
    if (path === "/api/authoring/v1/forms/submit" && request.method === "POST") return this.submit(request);
    return Response.json({ code: "not_found", reason: "route", title: "Not found", status: 404 }, { status: 404 });
  }

  private async submit(request: Request): Promise<Response> {
    const body = (await request.json()) as Record<string, unknown>;
    this.submissions.push({ url: request.url, headers: request.headers, body });
    if (this.submitHandler !== null) return this.submitHandler(request, body);
    const answers = (body["answers"] ?? {}) as Record<string, unknown>;
    const name = typeof answers["name"] === "string" ? answers["name"] : "";
    const email = typeof answers["email"] === "string" ? answers["email"] : "";
    if (name === "server-error") return Response.json({}, { status: 503 });
    if (name === "too-many") return Response.json({}, { status: 429, headers: { "Retry-After": "7" } });
    if (name === "success-page") {
      return Response.json({ status: "sent", successMessage: "Thank you for your message.", successPage: "/thanks" });
    }
    if (name === "evil-page") {
      return Response.json({ status: "sent", successMessage: "Thank you for your message.", successPage: "https://evil.example.net/thanks" });
    }
    const problems: Record<string, string> = {};
    if (email.length > 0 && !email.includes("@")) problems["email"] = "Enter a valid email address.";
    if (this.requireTopic && (typeof answers["topic"] !== "string" || (answers["topic"] as string).length === 0)) problems["topic"] = "Choose one of the options.";
    if (Object.keys(problems).length > 0) {
      return Response.json({ status: "problems", problems }, { status: 422 });
    }
    return Response.json({ status: "sent", successMessage: "Thank you for your message.", successPage: null });
  }

  /** The fake CMS's fetch, for a client in the same process. */
  readonly fetch: typeof fetch = async (input, init) => this.handle(new Request(input, init));

  /** Serves the CMS on a loopback port, for the built fixture site in another process. */
  async listen(): Promise<{ url: string; server: Server }> {
    let origin = "";
    const server = createServer(async (req, res) => {
      const chunks: Buffer[] = [];
      for await (const chunk of req) chunks.push(Buffer.from(chunk));
      const body = chunks.length === 0 ? undefined : Buffer.concat(chunks);
      const init: RequestInit = { method: req.method ?? "GET", headers: req.headers as Record<string, string>, ...(body === undefined ? {} : { body }) };
      const response = await this.handle(new Request(`${origin}${req.url ?? "/"}`, init));
      res.writeHead(response.status, Object.fromEntries(response.headers));
      res.end(Buffer.from(await response.arrayBuffer()));
    });
    await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
    const address = server.address();
    if (address === null || typeof address === "string") throw new Error("no port");
    origin = `http://127.0.0.1:${address.port}`;
    return { url: origin, server };
  }
}
