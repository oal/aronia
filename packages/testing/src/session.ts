// The framework-free half of @aronia-cms/testing (docs/spec/11-dx-testing.md#front-end-aronia-cmstesting): applying a seed plan,
// a worker's space (its own changeset and a preview token for it), a published sandbox subtree, and the tracker that
// cleans up what a test made. Everything goes through @aronia-cms/client's Authoring API client: one definition per
// operation, no shape of its own.

import { createAuthoringClient, type AuthoringClient, type AuthoringInput, type AuthoringOperationName, type AuthoringResult } from "@aronia-cms/client/authoring";
import {
  createClient,
  isAroniaError,
  type FieldsOf,
  type JsonValue,
  type AroniaClient,
  type SchemaInfo,
  type SchemaShape,
  type TypeKeyOf,
} from "@aronia-cms/client";
import type { DefinedPlan, PlanValue } from "./plan.js";

/** The cookie the front end's preview handshake sets (`@aronia-cms/preview`'s `PREVIEW_COOKIE`). */
export const PREVIEW_COOKIE = "aronia_preview";

export interface AroniaTestingOptions {
  /** The host's base URL. Default `ARONIA_URL`, else `http://localhost:5180`. */
  baseUrl?: string;
  /** An Authoring API token that may write, publish and create preview tokens. Default `ARONIA_TOKEN`. */
  token?: string;
  /** The site the tests run against. */
  site: string;
  /** The generated `schema` constant, for the preview-bound Query client's typed `select`. */
  schema?: SchemaInfo;
  /** How long a worker's preview token lasts. Default two hours. */
  previewLifetimeMs?: number;
  fetch?: typeof fetch;
}

/** Where a sandbox subtree goes, and what its root page is: a page type, the parent, and its fields for a name. */
export interface SandboxOptions<S extends SchemaShape> {
  type: S["pageTypes"] & TypeKeyOf<S>;
  /** The published page the sandbox goes under (an entry id, such as a seed ref). */
  parent: string;
  /** The root page's fields; `name` is unique per worker and run (`sandbox-w0-…`), a slug as it is. */
  fields: (name: string) => { [F in keyof FieldsOf<S, S["pageTypes"] & TypeKeyOf<S>>]?: PlanValue };
  locale?: string;
}

function env(name: string): string | undefined {
  return (globalThis as { process?: { env: Record<string, string | undefined> } }).process?.env[name];
}

/** A short id for this run, so two runs' changesets and sandboxes never share a name. */
const RUN = Math.random().toString(36).slice(2, 8);

/** The title prefix of a worker's changeset; with `(run …)` after the worker's label. */
const WORKER_TITLE = "Playwright: ";

/** A worker changeset's title: the prefix, the worker's label, and its run. */
const WORKER_CHANGESET = /^Playwright: .+ \(run ([a-z0-9]{6})\)$/;

/** The start of a worker changeset's description, which no person writes: what marks it as @aronia-cms/testing's. */
const WORKER_MARK = "Written by @aronia-cms/testing;";

/**
 * Where a worker changeset's description records the id its sandbox root has (or will have): chosen before anything is
 * created, so a worker that crashes at any point leaves its sandbox findable, and nothing else ever is.
 */
const SANDBOX_ROOT = /Sandbox root: ([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\./;

/** A random UUID (v4) for an entry id chosen up front. */
function randomId(): string {
  const crypto = (globalThis as { crypto?: { randomUUID?: () => string } }).crypto;
  if (crypto?.randomUUID) return crypto.randomUUID();
  const hex = Array.from({ length: 32 }, () => Math.floor(Math.random() * 16).toString(16));
  hex[12] = "4";
  hex[16] = ((parseInt(hex[16]!, 16) & 0x3) | 0x8).toString(16);
  const h = hex.join("");
  return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
}

export interface LeftoverOptions {
  /** Only what is older than this (another run may be going on against the same host). Default two hours, a worker's preview lifetime. */
  olderThanMs?: number;
}

/** What a cleanup of earlier runs' leftovers removed. */
export interface Leftovers {
  /** Worker changesets abandoned. */
  changesets: string[];
  /** Sandbox entries deleted (roots and the pages under them). */
  sandboxEntries: string[];
}

/** A connection to a host for tests: the Authoring API client, and the calls the fixtures make. */
export class AroniaSession {
  readonly baseUrl: string;
  readonly site: string;
  readonly authoring: AuthoringClient;
  readonly options: AroniaTestingOptions;
  private lastConfirmToken: string | null = null;

  constructor(options: AroniaTestingOptions) {
    this.options = options;
    this.baseUrl = (options.baseUrl ?? env("ARONIA_URL") ?? "http://localhost:5180").replace(/\/$/, "");
    this.site = options.site;
    const token = options.token ?? env("ARONIA_TOKEN") ?? null;
    const doFetch = options.fetch ?? globalThis.fetch.bind(globalThis);
    // The dry run's confirm token comes back in a header, which the client doesn't return: kept from the response.
    const recording: typeof fetch = async (input, init) => {
      const response = await doFetch(input, init);
      this.lastConfirmToken = response.headers.get("aronia-confirm-token");
      return response;
    };
    this.authoring = createAuthoringClient({ baseUrl: this.baseUrl, token: () => token, fetch: recording });
  }

  /**
   * Calls an operation; where the host asks for a confirmation (`needs_confirmation`), runs the dry run and repeats the
   * call with its confirm token, as a person confirming what a test set out to do.
   */
  async call<K extends AuthoringOperationName>(operation: K, input: AuthoringInput<K>): Promise<AuthoringResult<K>> {
    const call = this.authoring.call as (operation: K, input: AuthoringInput<K>, options?: { dryRun?: boolean; confirmToken?: string }) => Promise<AuthoringResult<K>>;
    try {
      return await call(operation, input);
    } catch (error) {
      if (!isAroniaError(error, "needs_confirmation")) throw error;
      await call(operation, input, { dryRun: true });
      const confirmToken = this.lastConfirmToken;
      if (!confirmToken) throw error;
      return call(operation, input, { confirmToken });
    }
  }

  /** Applies a plan (idempotent: its ids are deterministic), following a run to its end when the plan is large. */
  async applyPlan(defined: DefinedPlan): Promise<AuthoringResult<"plans.apply">> {
    const result = await this.call("plans.apply", { plan: defined.plan as unknown as AuthoringInput<"plans.apply">["plan"] });
    if (!result.run) return result;
    for (let run = result.run; ; ) {
      if (run.finishedAt !== null) {
        if (run.state !== "succeeded") throw new Error(`Applying the plan failed: ${JSON.stringify(run.problem)}`);
        return run.result as unknown as AuthoringResult<"plans.apply">;
      }
      await new Promise((resolve) => setTimeout(resolve, 250));
      run = await this.call("runs.get", { run: run.id });
    }
  }

  /**
   * Removes what earlier runs left behind when a worker crashed before its end (its fixture teardown never ran): their
   * worker changesets still open (abandoned) and the published sandbox subtrees they recorded (deleted, deepest first),
   * older than `olderThanMs` and never this run's. Only a changeset this package made (its title and the mark its
   * description starts with) counts, and only the sandbox root it recorded and the pages below it are deleted: no other
   * page, whatever its slug. Every open changeset is looked at (page by page). A worker's preview token expires by
   * itself. `aroniaGlobalSetup` runs it first.
   */
  async cleanupLeftovers(options: LeftoverOptions = {}): Promise<Leftovers> {
    const before = Date.now() - (options.olderThanMs ?? 2 * 60 * 60 * 1000);
    const old = (at: string) => Date.parse(at) < before;
    const left: Leftovers = { changesets: [], sandboxEntries: [] };
    const crashed: { id: string; sandbox: string | null }[] = [];
    for (let after: string | null = null; ; ) {
      const page: AuthoringResult<"changesets.list"> = await this.call("changesets.list", { state: "open", limit: 200, ...(after !== null ? { after } : {}) });
      for (const changeset of page.items) {
        const run = WORKER_CHANGESET.exec(changeset.title)?.[1];
        if (run === undefined || run === RUN || !old(changeset.createdAt)) continue;
        const view = await this.call("changesets.get", { changeset: changeset.id });
        if (!(view.description ?? "").startsWith(WORKER_MARK)) continue;
        crashed.push({ id: changeset.id, sandbox: SANDBOX_ROOT.exec(view.description ?? "")?.[1] ?? null });
      }
      if (!page.next || page.items.length === 0) break;
      after = page.next;
    }
    const roots = new Set(crashed.map((c) => c.sandbox).filter((id): id is string => id !== null));
    if (roots.size > 0) {
      // A recorded root's published subtree: its route, and every route below it.
      const query = createClient<SchemaShape>({ baseUrl: this.baseUrl, ...(this.options.fetch ? { fetch: this.options.fetch } : {}) });
      const routes: { id: string; path: string }[] = [];
      for await (const list of query.pages(query.q.routes({ site: this.site }))) routes.push(...list.items);
      const doomed = new Map<string, number>();
      // A sandbox is never the site root: a root recorded at "/" (a misuse) would take the whole site with it.
      for (const root of routes.filter((r) => roots.has(r.id) && r.path !== "/")) {
        const below = `${root.path}/`;
        for (const route of routes) {
          if (route.id === root.id || route.path.startsWith(below)) {
            doomed.set(route.id, Math.max(doomed.get(route.id) ?? 0, route.path.split("/").filter((s) => s.length > 0).length));
          }
        }
      }
      for (const [id] of [...doomed].sort((a, b) => b[1] - a[1])) {
        try {
          await this.call("entries.delete", { entry: id, target: "shared" });
          left.sandboxEntries.push(id);
        } catch (error) {
          if (!isAroniaError(error, "not_found")) throw error;
        }
      }
    }
    // Abandoned once its sandbox is gone: a cleanup that fails halfway finds the changeset, and so the sandbox, again.
    for (const changeset of crashed) {
      await this.call("changesets.abandon", { changeset: changeset.id });
      left.changesets.push(changeset.id);
    }
    return left;
  }

  /** A worker's space: a changeset of its own and a preview token that shows it over published content. */
  async openWorker(label: string): Promise<WorkerSpace> {
    // The sandbox root's id is chosen now and recorded on the changeset, before the sandbox exists.
    const sandboxRoot = randomId();
    const changeset = await this.call("changesets.create", {
      title: `${WORKER_TITLE}${label} (run ${RUN})`,
      description: `${WORKER_MARK} abandoned when the worker ends. Sandbox root: ${sandboxRoot}.`,
    });
    const expiresAt = new Date(Date.now() + (this.options.previewLifetimeMs ?? 2 * 60 * 60 * 1000)).toISOString();
    const preview = await this.call("preview.createToken", { site: this.site, changesets: [changeset.id], shared: false, expiresAt });
    // Only a repeated call's answer has no secret, and this call has no idempotency key to be repeated by.
    if (preview.secret === null) throw new Error("The host answered without the preview token's secret.");
    return new WorkerSpace(this, label, changeset.id, preview.secret, preview.token.id, sandboxRoot);
  }
}

/** A worker's own changeset and the preview token for it; the published sandbox, opened when first asked for. */
export class WorkerSpace {
  private sandboxOpening: Promise<Sandbox> | null = null;

  constructor(
    readonly session: AroniaSession,
    readonly label: string,
    readonly changeset: string,
    readonly previewToken: string,
    private readonly previewTokenId: string,
    /** The id the sandbox root gets (recorded on the worker's changeset, so a crashed worker's sandbox is found). */
    readonly sandboxRoot: string,
  ) {}

  /** A Query API client that reads through the worker's preview token (its changeset over published content). */
  query<S extends SchemaShape>(): AroniaClient<S> {
    const { session } = this;
    return createClient<S>({
      baseUrl: session.baseUrl,
      token: this.previewToken,
      // Bound to the tests' site: with a schema of several sites a client without one can't read.
      site: session.site as keyof S["sites"] & string,
      ...(session.options.schema ? { schema: session.options.schema } : {}),
      ...(session.options.fetch ? { fetch: session.options.fetch } : {}),
    });
  }

  /** The worker's sandbox subtree, published (opened on first use, deleted when the worker ends). */
  sandbox<S extends SchemaShape>(options: SandboxOptions<S> | undefined): Promise<Sandbox> {
    if (!options) return Promise.reject(new Error("This test needs a sandbox: give aroniaTest a sandbox option (the page type, the parent and its fields)."));
    this.sandboxOpening ??= Sandbox.open(this.session, options as unknown as SandboxOptions<SchemaShape>, `sandbox-${this.label.replace(/[^a-z0-9]+/gi, "-").toLowerCase()}-${RUN}`,
      this.sandboxRoot);
    return this.sandboxOpening;
  }

  /** Ends the worker: the sandbox deleted, the changeset abandoned (everything written in it goes), the token revoked. */
  async close(): Promise<void> {
    const problems: unknown[] = [];
    if (this.sandboxOpening) {
      await (await this.sandboxOpening).close().catch((e: unknown) => problems.push(e));
    }
    await this.session.call("changesets.abandon", { changeset: this.changeset }).catch((e: unknown) => problems.push(e));
    await this.session.call("tokens.revoke", { token: this.previewTokenId }).catch((e: unknown) => problems.push(e));
    if (problems.length > 0) throw new AggregateError(problems, `Cleaning up ${this.label} failed`);
  }
}

/** A published subtree for tests that need truly published state: a root page, and pages under it, deleted at the end. */
export class Sandbox {
  /** Everything published here, the root first: deleted in reverse order. */
  private readonly published: string[] = [];

  private constructor(
    readonly session: AroniaSession,
    readonly root: string,
    readonly name: string,
    private readonly locale: string | undefined,
  ) {
    this.published.push(root);
  }

  static async open(session: AroniaSession, options: SandboxOptions<SchemaShape>, name: string, id: string): Promise<Sandbox> {
    const created = await session.call("entries.create", {
      id,
      type: options.type,
      site: session.site,
      parent: options.parent,
      fields: options.fields(name) as { [key: string]: JsonValue },
      ...(options.locale ? { locale: options.locale } : {}),
      target: "shared",
    });
    await session.call("entries.publish", { entry: created.entry.id });
    return new Sandbox(session, created.entry.id, name, options.locale);
  }

  /** Creates and publishes an entry (a page under the root unless `parent` says otherwise). */
  async publish(type: string, fields: { [key: string]: PlanValue }, options: { parent?: string | null; locale?: string } = {}): Promise<string> {
    const locale = options.locale ?? this.locale;
    const created = await this.session.call("entries.create", {
      type,
      site: this.session.site,
      ...(options.parent !== null ? { parent: options.parent ?? this.root } : {}),
      fields: fields as { [key: string]: JsonValue },
      ...(locale ? { locale } : {}),
      target: "shared",
    });
    await this.session.call("entries.publish", { entry: created.entry.id });
    this.published.push(created.entry.id);
    return created.entry.id;
  }

  /** Deletes one entry it published (before the sandbox ends). */
  async remove(id: string): Promise<void> {
    await this.session.call("entries.delete", { entry: id, target: "shared" });
    const index = this.published.indexOf(id);
    if (index >= 0) this.published.splice(index, 1);
  }

  /** Forgets an entry, so the sandbox's end doesn't delete it (`keep: true`). */
  release(id: string): void {
    const index = this.published.indexOf(id);
    if (index > 0) this.published.splice(index, 1);
  }

  /** Deletes everything it published, children before parents. */
  async close(): Promise<void> {
    for (const id of [...this.published].reverse()) {
      try {
        await this.session.call("entries.delete", { entry: id, target: "shared" });
      } catch (error) {
        if (!isAroniaError(error, "not_found")) throw error;
      }
    }
    this.published.length = 0;
  }
}

/** The field names of a type, or of every type in a union (distributed: any of them). */
type FieldNamesOf<S extends SchemaShape, K> = K extends TypeKeyOf<S> ? keyof FieldsOf<S, K> & string : never;

/** What `cms.create` made: the entry's id, where it went, and its read in that layer. */
export interface Created {
  id: string;
  /** `changeset` (the worker's: seen only through its preview) or `published` (the sandbox: seen by everyone). */
  in: "changeset" | "published";
}

export interface CreateOptions {
  /** A tree page's parent (an id; a seed ref). In the sandbox, its root by default. */
  parent?: string;
  locale?: string;
  /** Publish it, in the worker's sandbox, instead of drafting it in the worker's changeset. */
  published?: boolean;
  /** Leave it behind after the test (a draft in the worker's changeset stays until the worker ends). */
  keep?: boolean;
}

/**
 * The `cms` fixture (docs/spec/11-dx-testing.md#front-end-aronia-cmstesting): writes go into the worker's changeset (the
 * site in the test's browser shows them through the preview token), or published into its sandbox; what a test created
 * or changed is cleaned up after it unless `keep: true`.
 */
export class Cms<S extends SchemaShape> {
  private readonly created: { id: string; in: "changeset" | "published" }[] = [];
  private readonly touched = new Set<string>();

  constructor(
    readonly worker: WorkerSpace,
    private readonly sandboxOptions: SandboxOptions<S> | undefined,
  ) {}

  /** The worker's changeset. */
  get changeset(): string {
    return this.worker.changeset;
  }

  /** The Authoring API client (any operation, as the token allows). */
  get authoring(): AuthoringClient {
    return this.worker.session.authoring;
  }

  /** A Query API client reading through the worker's preview token: what the test's browser sees. */
  get query(): AroniaClient<S> {
    return this.worker.query<S>();
  }

  /** Creates an entry: a draft in the worker's changeset, or with `published: true` published in its sandbox. */
  async create<K extends TypeKeyOf<S>>(type: K, fields: { [F in keyof FieldsOf<S, K>]?: PlanValue }, options: CreateOptions = {}): Promise<Created> {
    if (options.published) {
      const sandbox = await this.worker.sandbox(this.sandboxOptions);
      const id = await sandbox.publish(type, fields as { [key: string]: PlanValue }, {
        ...(options.parent !== undefined ? { parent: options.parent } : {}),
        ...(options.locale ? { locale: options.locale } : {}),
      });
      if (options.keep) sandbox.release(id);
      else this.created.push({ id, in: "published" });
      return { id, in: "published" };
    }
    const result = await this.worker.session.call("entries.create", {
      type,
      site: this.worker.session.site,
      ...(options.parent ? { parent: options.parent } : {}),
      fields: fields as { [key: string]: JsonValue },
      ...(options.locale ? { locale: options.locale } : {}),
      changeset: this.worker.changeset,
    });
    if (!options.keep) this.created.push({ id: result.entry.id, in: "changeset" });
    return { id: result.entry.id, in: "changeset" };
  }

  /**
   * Changes an entry's fields in the worker's changeset (the draft is dropped after the test unless `keep`). Field names
   * are checked against the schema: any type's fields, or with `type` that type's only.
   */
  async update<K extends TypeKeyOf<S> = TypeKeyOf<S>>(
    id: string,
    fields: { [F in FieldNamesOf<S, K>]?: PlanValue },
    options: { type?: K; locale?: string; keep?: boolean } = {},
  ): Promise<void> {
    await this.worker.session.call("entries.update", {
      entry: id,
      set: fields as { [key: string]: JsonValue },
      ...(options.locale ? { locale: options.locale } : {}),
      changeset: this.worker.changeset,
    });
    if (!options.keep) this.touched.add(id);
  }

  /** Undoes what the test made: drafts leave the worker's changeset (entries created there go with them), sandbox entries are deleted. */
  async cleanup(): Promise<void> {
    const sandbox = this.created.some((c) => c.in === "published") ? await this.worker.sandbox(this.sandboxOptions) : null;
    for (const item of [...this.created].reverse()) {
      if (item.in === "published") await sandbox!.remove(item.id);
      else await this.removeFromChangeset(item.id);
      this.touched.delete(item.id);
    }
    for (const id of this.touched) await this.removeFromChangeset(id);
    this.created.length = 0;
    this.touched.clear();
  }

  private async removeFromChangeset(id: string): Promise<void> {
    try {
      await this.worker.session.call("changesets.removeEntry", { changeset: this.worker.changeset, entry: id });
    } catch (error) {
      if (!isAroniaError(error, "not_found")) throw error;
    }
  }
}
