// The Content tree's data (docs/spec/13-admin.md#content): the site's pages as the tab's layer has them, read with
// sites.tree a level at a time. The top level is a walk of depth 0; a page's children are a walk rooted at it, depth 1
// (the root itself, depth 0, is left out). Each level pages with the walk's cursor ("Show more"), so what the tree reads
// follows what is open, never the site's size. After a move or another change the levels that are loaded are read
// again, each up to as many pages as it showed. The panel's tree and the page to organise on share one store per site,
// layer and locale (treeStoreFor). A page opened some other way is found by climbing from it (reveal), and is pinned: the
// panel shows it in its level even when it is further down than what is read.
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import type { Placed } from "./rules.js";

export type TreeNode = AuthoringResult<"sites.tree">["items"][number];

/** One level: a parent's children (or the top level) as far as they are read. */
export interface Level {
  items: readonly TreeNode[];
  next: string | null;
  loading: boolean;
  error: unknown;
  /** How many pages it has in all, as the core counted them (`more`: at least so many); null on a host that doesn't count. */
  count: { count: number; more: boolean } | null;
}

export interface TreeScope {
  site: string;
  changeset: string | null;
  locale: string | null;
}

/** The key of the top level among the levels. */
export const TOP = "";

/** Pages per level read. */
export const TREE_PAGE = 50;

/** The stores kept per client: going back to a layer shows its tree at once, read again behind it. */
const KEPT_STORES = 6;

/** How many pages stay pinned after something was done with them, the latest ones. */
const KEPT_PAGES = 10;

/** The most a level is read again with in one call (sites.tree's limit). */
const MAX_LIMIT = 200;

/** What the owner of a kept page's pin starts with. */
const KEPT = "kept:";

/** A page found from outside its level, and the pages above it, from the page up. */
interface Pin {
  id: string;
  nodes: readonly TreeNode[];
}

export class TreeStore {
  private readonly levels = new Map<string, Level>();
  private readonly placed = new Map<string, Placed>();
  private readonly pins = new Map<string, Pin>();
  private readonly turns = new Map<string, number>();
  private readonly listeners = new Set<() => void>();
  private version = 0;
  private refreshing: Promise<void> | null = null;
  /** Whether the refresh has begun to read: until then others may join it. */
  private reading = false;
  private queued: Promise<void> | null = null;

  constructor(
    private readonly api: AuthoringClient,
    readonly scope: TreeScope,
  ) {}

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  };

  getVersion = (): number => this.version;

  private changed(): void {
    this.version++;
    for (const listener of [...this.listeners]) listener();
  }

  /** A level as far as it is read (undefined: never asked for). */
  level(parent: string): Level | undefined {
    return this.levels.get(parent);
  }

  /** A page the tree has read: its id, type and the page it sits under. */
  find = (id: string): Placed | undefined => this.placed.get(id);

  node(id: string): TreeNode | undefined {
    const parent = this.placed.get(id)?.parent ?? TOP;
    return this.levels.get(parent)?.items.find((n) => n.id === id) ?? this.pinned(id);
  }

  private pinned(id: string): TreeNode | undefined {
    for (const pin of this.pins.values()) {
      const node = pin.nodes.find((n) => n.id === id);
      if (node) return node;
    }
    return undefined;
  }

  /** The pinned pages of a level that aren't among what is read of it. */
  pinnedIn(parent: string): readonly TreeNode[] {
    const items = this.levels.get(parent)?.items ?? [];
    const found = new Map<string, TreeNode>();
    for (const pin of this.pins.values()) {
      for (const node of pin.nodes) if ((node.parent ?? TOP) === parent && !items.some((n) => n.id === node.id)) found.set(node.id, node);
    }
    return [...found.values()];
  }

  /** The pages beside a page, in order (its parent's level as read). */
  siblings(id: string): readonly TreeNode[] {
    const parent = this.placed.get(id)?.parent ?? TOP;
    return this.levels.get(parent)?.items ?? [];
  }

  private layer() {
    return {
      ...(this.scope.changeset ? { changeset: this.scope.changeset } : {}),
      ...(this.scope.locale ? { locale: this.scope.locale } : {}),
    };
  }

  private async page(parent: string, cursor: string | null, limit: number) {
    const answer = await this.api.call("sites.tree", {
      site: this.scope.site,
      ...(parent === TOP ? {} : { root: parent }),
      depth: parent === TOP ? 0 : 1,
      limit,
      // The level's pages are counted with its first ones.
      ...(cursor ? { cursor } : { count: true }),
      ...this.layer(),
    });
    // Below a page the walk starts at the page itself (depth 0): only its children are the level's.
    const items = parent === TOP ? answer.items : answer.items.filter((n) => n.depth === 1);
    return { items, next: answer.next, count: answer.childCount ?? null };
  }

  /** One page as the tree has it, with the page it sits under; undefined for an entry that isn't in this site's tree. */
  private async one(id: string): Promise<TreeNode | undefined> {
    try {
      const answer = await this.api.call("sites.tree", { site: this.scope.site, root: id, depth: 0, limit: 1, ...this.layer() });
      return answer.items.find((n) => n.id === id);
    } catch (error) {
      if (isAroniaError(error, "not_found")) return undefined;
      throw error;
    }
  }

  private remember(parent: string, items: readonly TreeNode[]): void {
    for (const n of items) this.placed.set(n.id, { id: n.id, type: n.type, parent: parent === TOP ? null : parent });
  }

  /** Reads a level's first page, or its next one with `more`; a level already read (and not asked for more) stays. */
  async load(parent: string, more = false): Promise<void> {
    const before = this.levels.get(parent);
    if (before?.loading) return;
    if (before && !more && before.error === null) return;
    if (more && (!before || before.next === null)) return;
    this.levels.set(parent, { items: before?.items ?? [], next: before?.next ?? null, loading: true, error: null, count: before?.count ?? null });
    this.changed();
    try {
      const page = await this.page(parent, more ? (before?.next ?? null) : null, TREE_PAGE);
      // What was read meanwhile (a refresh) stays, with this page after it.
      const kept = more ? (this.levels.get(parent)?.items ?? []) : [];
      this.remember(parent, page.items);
      this.levels.set(parent, { items: [...kept, ...page.items.filter((n) => !kept.some((c) => c.id === n.id))], next: page.next, loading: false, error: null, count: page.count ?? before?.count ?? null });
    } catch (error) {
      const now = this.levels.get(parent);
      this.levels.set(parent, { items: now?.items ?? [], next: now?.next ?? null, loading: false, error, count: now?.count ?? null });
    }
    this.changed();
  }

  /**
   * Reads every loaded level again (after a move, a creation, a delete), each as far as it showed: a page of up to 200,
   * then further pages until it holds as many as before. A level whose page is gone from its parent's is dropped. Asked
   * for by several at once (the panel's tree and the stage's), it reads once; asked for while one reads, another follows
   * it, since the first may have read what has changed since.
   */
  refresh(): Promise<void> {
    if (this.refreshing && !this.reading) return this.refreshing;
    if (this.refreshing) {
      this.queued ??= this.refreshing.then(() => {
        this.queued = null;
        return this.refresh();
      });
      return this.queued;
    }
    // Those that ask in the same turn of the event loop join this one.
    this.refreshing = new Promise((resolve) => setTimeout(resolve))
      .then(() => {
        this.reading = true;
        return this.readAgain();
      })
      .finally(() => {
        this.reading = false;
        this.refreshing = null;
      });
    return this.refreshing;
  }

  private async readAgain(): Promise<void> {
    const parents = [...this.levels.keys()];
    // The pages above the pinned ones, each read once however many are pinned under it.
    const read = new Map<string, Promise<TreeNode | undefined>>();
    const anew = (id: string) => {
      const answer = read.get(id) ?? this.one(id);
      read.set(id, answer);
      return answer;
    };
    const shown = (parent: string) => this.levels.get(parent)?.items.length ?? 0;
    const [results] = await Promise.all([
      Promise.all(
        parents.map(async (parent) => {
          const limit = Math.min(MAX_LIMIT, Math.max(TREE_PAGE, shown(parent)));
          try {
            const items: TreeNode[] = [];
            let cursor: string | null = null;
            let count: Level["count"] = null;
            do {
              const page = await this.page(parent, cursor, limit);
              items.push(...page.items);
              cursor = page.next;
              count ??= page.count;
            } while (cursor !== null && items.length < shown(parent));
            return { parent, level: { items, next: cursor, loading: false, error: null, count } satisfies Level };
          } catch (error) {
            return { parent, level: { items: this.levels.get(parent)?.items ?? [], next: this.levels.get(parent)?.next ?? null, loading: false, error, count: this.levels.get(parent)?.count ?? null } satisfies Level };
          }
        }),
      ),
      ...[...this.pins].map(async ([owner, pin]) => {
        const turn = this.turns.get(owner);
        const nodes = await this.climb(pin.id, anew).catch(() => pin.nodes);
        if (this.turns.get(owner) !== turn) return;
        if (nodes) this.pins.set(owner, { id: pin.id, nodes });
        else this.pins.delete(owner);
      }),
    ]);
    for (const { parent, level } of results) this.levels.set(parent, level);
    this.placed.clear();
    this.place();
    for (const parent of parents) {
      if (parent !== TOP && !this.placed.has(parent)) this.levels.delete(parent);
    }
    this.changed();
  }

  /** Places every page read: the levels' (parents first, so each is under the level that holds it now), then the pinned. */
  private place(): void {
    for (const [parent, level] of this.levels) this.remember(parent, level.items);
    for (const pin of this.pins.values()) {
      for (const n of pin.nodes) if (!this.placed.has(n.id)) this.remember(n.parent ?? TOP, [n]);
    }
  }

  /** A page and the pages above it, from the page up: as read already, or one read for each that isn't (every one, by `anew`). */
  private async climb(id: string, anew?: (id: string) => Promise<TreeNode | undefined>): Promise<TreeNode[] | null> {
    const nodes: TreeNode[] = [];
    let at: string | null = id;
    while (at !== null && !nodes.some((n) => n.id === at)) {
      const known: TreeNode | undefined = anew ? undefined : this.node(at);
      const node: TreeNode | undefined = known ?? (await (anew ?? ((page: string) => this.one(page)))(at));
      if (!node) return null;
      nodes.push(node);
      at = known ? (this.placed.get(at)?.parent ?? null) : node.parent;
    }
    return nodes;
  }

  /**
   * Finds a page wherever it is in the tree, reads the levels down to it and pins it. Answers the pages above it, the
   * topmost first, or null for an entry that isn't in this tree (and when the same owner asked for another meanwhile).
   */
  async reveal(owner: string, id: string): Promise<readonly string[] | null> {
    const turn = (this.turns.get(owner) ?? 0) + 1;
    this.turns.set(owner, turn);
    const stale = () => this.turns.get(owner) !== turn;
    let nodes: TreeNode[] | null;
    try {
      nodes = await this.climb(id);
    } catch {
      return null;
    }
    if (stale()) return null;
    if (nodes === null) {
      if (this.pins.delete(owner)) this.changed();
      return null;
    }
    this.pins.set(owner, { id, nodes });
    this.place();
    this.changed();
    const above = nodes.slice(1).map((n) => n.id).reverse();
    await Promise.all([TOP, ...above].map((parent) => this.load(parent)));
    // A page made or moved since its level was read: read again what is out of date.
    const missing = nodes.some((n) => {
      const level = this.levels.get(n.parent ?? TOP);
      return level !== undefined && !level.loading && level.error === null && level.next === null && !level.items.some((i) => i.id === n.id);
    });
    if (missing || nodes.slice(1).some((n) => !(this.node(n.id)?.hasChildren ?? false))) await this.refresh();
    return stale() ? null : above;
  }

  /** The owner's page is no longer pinned. */
  release(owner: string): void {
    this.turns.set(owner, (this.turns.get(owner) ?? 0) + 1);
    if (this.pins.delete(owner)) this.changed();
  }

  /** Keeps a page shown in the panel, wherever it is in its level, once something was done with it (made, copied, moved). */
  async keep(id: string): Promise<void> {
    const owner = `${KEPT}${id}`;
    const turn = (this.turns.get(owner) ?? 0) + 1;
    this.turns.set(owner, turn);
    const nodes = await this.climb(id, (page) => this.one(page)).catch(() => null);
    if (nodes === null || this.turns.get(owner) !== turn) return;
    // The latest last; the first goes.
    this.pins.delete(owner);
    this.pins.set(owner, { id, nodes });
    const kept = [...this.pins.keys()].filter((key) => key.startsWith(KEPT));
    for (const oldest of kept.slice(0, Math.max(0, kept.length - KEPT_PAGES))) this.pins.delete(oldest);
    this.place();
    this.changed();
  }

  /** Whether a page is kept shown (keep). */
  keeps(id: string): boolean {
    return this.pins.has(`${KEPT}${id}`);
  }

  /** The pages above one, as far as they are read: the nearest first. */
  above(id: string): readonly string[] {
    const above: string[] = [];
    let at = this.placed.get(id)?.parent ?? null;
    while (at !== null && !above.includes(at)) {
      above.push(at);
      at = this.placed.get(at)?.parent ?? null;
    }
    return above;
  }

  /** Reads one page again where it stands (its title, status and marks), after its form saved. */
  async reread(id: string): Promise<void> {
    if (!this.node(id)) return;
    const node = await this.one(id).catch(() => undefined);
    if (!node) return;
    const swap = (nodes: readonly TreeNode[]) => nodes.map((n) => (n.id === id ? { ...node, depth: n.depth } : n));
    for (const [parent, level] of this.levels) if (level.items.some((n) => n.id === id)) this.levels.set(parent, { ...level, items: swap(level.items) });
    for (const [owner, pin] of this.pins) if (pin.nodes.some((n) => n.id === id)) this.pins.set(owner, { ...pin, nodes: swap(pin.nodes) });
    this.changed();
  }
}

const stores = new WeakMap<AuthoringClient, Map<string, TreeStore>>();

/** The one store for a site's tree in a layer and locale. */
export function treeStoreFor(api: AuthoringClient, scope: TreeScope): TreeStore {
  const kept = stores.get(api) ?? new Map<string, TreeStore>();
  stores.set(api, kept);
  const key = JSON.stringify([scope.site, scope.changeset, scope.locale]);
  const store = kept.get(key) ?? new TreeStore(api, scope);
  // The latest used last; the first goes.
  kept.delete(key);
  kept.set(key, store);
  for (const oldest of [...kept.keys()].slice(0, Math.max(0, kept.size - KEPT_STORES))) kept.delete(oldest);
  return store;
}
