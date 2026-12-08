// The Content tree's data (docs/spec/13-admin.md#content): the site's pages as the tab's layer has them, read with
// sites.tree a level at a time. The top level is a walk of depth 0; a page's children are a walk rooted at it, depth 1
// (the root itself, depth 0, is left out). Each level pages with the walk's cursor ("Show more"), so what the tree reads
// follows what is open, never the site's size. After a move or another change the levels that are loaded are read
// again, each up to as many pages as it showed.
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import type { Placed } from "./rules.js";

export type TreeNode = AuthoringResult<"sites.tree">["items"][number];

/** One level: a parent's children (or the top level) as far as they are read. */
export interface Level {
  items: readonly TreeNode[];
  next: string | null;
  loading: boolean;
  error: unknown;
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

/** The most a level is read again with in one call (sites.tree's limit). */
const MAX_LIMIT = 200;

export class TreeStore {
  private readonly levels = new Map<string, Level>();
  private readonly placed = new Map<string, Placed>();
  private readonly listeners = new Set<() => void>();
  private version = 0;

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
    return this.levels.get(parent)?.items.find((n) => n.id === id);
  }

  /** The pages beside a page, in order (its parent's level as read). */
  siblings(id: string): readonly TreeNode[] {
    const parent = this.placed.get(id)?.parent ?? TOP;
    return this.levels.get(parent)?.items ?? [];
  }

  private async page(parent: string, cursor: string | null, limit: number) {
    const answer = await this.api.call("sites.tree", {
      site: this.scope.site,
      ...(parent === TOP ? {} : { root: parent }),
      depth: parent === TOP ? 0 : 1,
      limit,
      ...(cursor ? { cursor } : {}),
      ...(this.scope.changeset ? { changeset: this.scope.changeset } : {}),
      ...(this.scope.locale ? { locale: this.scope.locale } : {}),
    });
    // Below a page the walk starts at the page itself (depth 0): only its children are the level's.
    const items = parent === TOP ? answer.items : answer.items.filter((n) => n.depth === 1);
    return { items, next: answer.next };
  }

  private remember(parent: string, items: readonly TreeNode[]): void {
    for (const n of items) this.placed.set(n.id, { id: n.id, type: n.type, parent: parent === TOP ? null : parent });
  }

  /** Reads a level's first page, or its next one with `more`; a level already read (and not asked for more) stays. */
  async load(parent: string, more = false): Promise<void> {
    const current = this.levels.get(parent);
    if (current?.loading) return;
    if (current && !more && current.error === null) return;
    if (more && (!current || current.next === null)) return;
    this.levels.set(parent, { items: current?.items ?? [], next: current?.next ?? null, loading: true, error: null });
    this.changed();
    try {
      const page = await this.page(parent, more ? (current?.next ?? null) : null, TREE_PAGE);
      const items = more ? [...(current?.items ?? []), ...page.items.filter((n) => !current?.items.some((c) => c.id === n.id))] : page.items;
      this.remember(parent, page.items);
      this.levels.set(parent, { items, next: page.next, loading: false, error: null });
    } catch (error) {
      this.levels.set(parent, { items: current?.items ?? [], next: current?.next ?? null, loading: false, error });
    }
    this.changed();
  }

  /**
   * Reads every loaded level again (after a move, a creation, a delete), each as far as it showed: a page of up to 200,
   * then further pages until it holds as many as before. A level whose page is gone from its parent's is dropped.
   */
  async refresh(): Promise<void> {
    const parents = [...this.levels.keys()];
    const results = await Promise.all(
      parents.map(async (parent) => {
        const shown = this.levels.get(parent)?.items.length ?? 0;
        const limit = Math.min(MAX_LIMIT, Math.max(TREE_PAGE, shown));
        try {
          const items: TreeNode[] = [];
          let cursor: string | null = null;
          do {
            const page = await this.page(parent, cursor, limit);
            items.push(...page.items);
            cursor = page.next;
          } while (cursor !== null && items.length < shown);
          return { parent, level: { items, next: cursor, loading: false, error: null } satisfies Level };
        } catch (error) {
          return { parent, level: { items: this.levels.get(parent)?.items ?? [], next: this.levels.get(parent)?.next ?? null, loading: false, error } satisfies Level };
        }
      }),
    );
    this.placed.clear();
    for (const { parent, level } of results) this.levels.set(parent, level);
    // Parents first, so each level's pages are placed under the level that holds them now.
    for (const { parent, level } of results) this.remember(parent, level.items);
    for (const parent of parents) {
      if (parent !== TOP && !this.placed.has(parent)) this.levels.delete(parent);
    }
    this.changed();
  }
}
