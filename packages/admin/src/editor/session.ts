// One open form's saving (docs/spec/13-admin.md#saving): changes are written about a second after typing stops, at once
// on blur, navigation and leaving the tab, as entries.update patches with only the changed paths, the revision the form
// last saw and an idempotency key. Whenever the form takes a newer state of the draft (an answer, a read after a
// conflict, a periodic refresh) what isn't saved yet is rebased on it: a path someone else changed shows both values.
// A refusal keeps the typed values in the form, held, with what the core said; the rest of the batch goes on. It holds
// no rule: what the core answers (warnings, refusals) is what the form shows.
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import { isAroniaError, type JsonValue } from "@aronia-cms/client";
import { isObject, type JsonObject } from "../model/diff.js";
import type { ActorLike } from "../model/review.js";
import {
  applyAsPatch,
  EditBuffer,
  getAt,
  isWithin,
  pathOf,
  toPatch,
  topOf,
  type Change,
  type FieldConflict,
  type Held,
  type ListOp,
  type Refusal,
  type Shape,
} from "../model/patch.js";

export type Entry = AuthoringResult<"entries.get">;
export type Sys = Entry["sys"];
export type Warning = AuthoringResult<"entries.update">["warnings"][number];

/** The save state the header shows: `attention` while a refused change or a conflict waits for the person. */
export type SaveState = "saved" | "saving" | "unsaved" | "attention";

/** A conflict shown on its field: yours, theirs, and who changed it (when the entry's events tell). */
export interface ConflictView extends FieldConflict {
  by: ActorLike | null;
}

/**
 * A conflict marker a publish left on the draft (docs/spec/03-content-model.md#changesets): the field changed on both
 * sides, the published version the draft's value was based on (`base`) and the one that changed it (`published`), the
 * published value now (`theirs`) and the draft's (`mine`). Resolved per field with drafts.resolveConflicts.
 */
export interface Marker {
  field: string;
  base: string | null;
  published: string | null;
  theirs: JsonValue;
  mine: JsonValue;
  at: string | null;
  locale: string | null;
}

/** Markers as entries.get (`sys.conflicts`) and write results (`draft.conflicts`) carry them. */
export function readMarkers(value: readonly JsonValue[] | null | undefined): Marker[] {
  const out: Marker[] = [];
  for (const m of value ?? []) {
    if (!isObject(m) || typeof m["field"] !== "string") continue;
    const text = (v: JsonValue | undefined) => (typeof v === "string" ? v : null);
    out.push({ field: m["field"], base: text(m["base"]), published: text(m["published"]), theirs: m["theirs"] ?? null, mine: m["mine"] ?? null, at: text(m["at"]), locale: text(m["locale"]) });
  }
  return out;
}

/** Where the form reads and writes: the entry, its locale (null for a type without variants) and the layer. */
export interface EditorTarget {
  entry: string;
  locale: string | null;
  changeset: string | null;
}

/** How long after the last change the form writes. */
export const AUTOSAVE_DELAY_MS = 1000;

export interface SessionOptions {
  delay?: number;
  /** The model's shape (which fields are single components), for paths into them. */
  shape?: Shape;
  /** A problem's index-based pointer (`/fields/sections/0/fields/headline`) as the form's path, read against these values (the draft with the refused batch applied, as the core counts). */
  locate?: (pointer: string, values: JsonObject) => string | null;
  /** Item keys and idempotency keys (tests make them predictable). */
  newKey?: () => string;
}

function fieldsOf(value: JsonValue | undefined): JsonObject {
  return isObject(value) ? value : {};
}

/** The conflict codes a re-read can settle. */
function isConflict(error: unknown): boolean {
  return isAroniaError(error) && error.code === "conflict" && (error.reason === "fieldConflict" || error.reason === "revisionMismatch");
}

/** Failures worth trying again as they are (the connection, the host being unavailable or failing). */
function isTransient(error: unknown): boolean {
  if (!isAroniaError(error)) return true;
  return error.status === 0 || error.code === "unavailable" || error.code === "internal" || error.code === "rate_limited";
}

function unescapePointer(segment: string): string {
  return segment.replace(/~1/g, "/").replace(/~0/g, "~");
}

export class EditorSession {
  readonly buffer: EditBuffer;
  sys: Sys;
  state: SaveState = "saved";
  /** The last write's warnings (problems a publish would refuse, `leasedBy`). */
  warnings: readonly Warning[] = [];
  savedAt: string | null = null;
  /** Changes stamp: every change of what the form shows bumps it. */
  version = 0;
  /** The form can't be written (someone else's lease, no permission). */
  readOnly = false;
  /** Conflict markers publishes left on the draft (shown on their fields until resolved). */
  markers: readonly Marker[] = [];

  private timer: ReturnType<typeof setTimeout> | undefined;
  private running: Promise<void> | null = null;
  private readonly listeners = new Set<() => void>();
  private disposed = false;
  private readonly delay: number;
  private readonly locate: SessionOptions["locate"];
  /** Who last changed a conflicting path's field, by path. */
  private readonly changedBy = new Map<string, ActorLike>();

  constructor(
    private readonly api: AuthoringClient,
    readonly target: EditorTarget,
    entry: Entry,
    options: SessionOptions = {},
  ) {
    this.buffer = new EditBuffer(fieldsOf(entry.fields), entry.sys.revision, options.newKey, options.shape);
    this.sys = entry.sys;
    this.markers = readMarkers(entry.sys.conflicts);
    this.delay = options.delay ?? AUTOSAVE_DELAY_MS;
    this.locate = options.locate;
  }

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  };

  getVersion = (): number => this.version;

  private changed(): void {
    this.version++;
    for (const listener of this.listeners) listener();
  }

  private cache: { server: JsonObject; inflight: unknown; pending: unknown; held: unknown; values: JsonObject } | null = null;

  /** What the form shows (computed again only when the buffer changed). */
  get values(): JsonObject {
    const b = this.buffer;
    const c = this.cache;
    if (c && c.server === b.server && c.inflight === b.inflight && c.pending === b.pending && c.held === b.held) return c.values;
    const values = b.local();
    this.cache = { server: b.server, inflight: b.inflight, pending: b.pending, held: b.held, values };
    return values;
  }

  /** The value at a path, as the form shows it. */
  valueAt(path: string): JsonValue | undefined {
    return getAt(this.values, path, this.buffer.shape);
  }

  /** Whether anything is waiting to be sent. */
  get dirty(): boolean {
    return this.buffer.dirty;
  }

  /** Whether anything typed isn't saved (waiting, refused, or in a conflict): leaving asks first. */
  get unsaved(): boolean {
    return this.buffer.unsaved;
  }

  /** A conflict at a path. */
  conflictAt(path: string): ConflictView | undefined {
    const c = this.buffer.conflicts.get(path);
    return c ? { ...c, by: this.changedBy.get(path) ?? null } : undefined;
  }

  /** Every conflict, in the order they came. */
  conflictList(): ConflictView[] {
    return [...this.buffer.conflicts.values()].map((c) => ({ ...c, by: this.changedBy.get(c.path) ?? null }));
  }

  /** Changes the core refused, held: at a path (a value there, or a list operation on the list there), or all. */
  heldAt(path?: string): Held[] {
    if (path === undefined) return this.buffer.held;
    return this.buffer.held.filter((h) => pathOf(h.change) === path || (h.change.kind === "op" && h.change.op.path === path));
  }

  /** Sets a value at a path; written about a second later (or on blur). */
  set(path: string, value: JsonValue, unset = false): void {
    if (this.readOnly) return;
    this.buffer.set(path, value, unset);
    this.schedule();
    this.changed();
  }

  /** A list operation (insert, move, remove); written about a second later. */
  op(op: ListOp): void {
    if (this.readOnly) return;
    this.buffer.op(op);
    this.schedule();
    this.changed();
  }

  /** Keeps yours after a conflict: set again (or removed again) on the draft as it is now. */
  keepMine(path: string): void {
    if (this.readOnly) return;
    this.buffer.keepMine(path);
    this.changedBy.delete(path);
    if (this.buffer.pending.length > 0) this.schedule();
    this.changed();
  }

  /** Takes theirs after a conflict: your value goes, the form shows what is saved. */
  takeTheirs(path: string): void {
    this.buffer.takeTheirs(path);
    this.changedBy.delete(path);
    this.updateState();
    this.changed();
  }

  /** Sends refused changes again (at or inside a path, or all). */
  retryHeld(path?: string): void {
    if (this.readOnly) return;
    this.buffer.releaseHeld(path);
    this.schedule();
    this.changed();
  }

  /** Drops refused changes (at or inside a path, or all): the form shows what is saved there. */
  discardHeld(path?: string): void {
    this.buffer.discardHeld(path);
    this.updateState();
    this.changed();
  }

  setReadOnly(readOnly: boolean): void {
    if (this.readOnly === readOnly) return;
    this.readOnly = readOnly;
    this.changed();
  }

  private updateState(): void {
    if (this.state === "saving" || this.state === "unsaved") return;
    this.state = this.buffer.held.length > 0 || this.buffer.conflicts.size > 0 ? "attention" : "saved";
  }

  private schedule(): void {
    if (this.disposed) return;
    // A batch that didn't arrive goes again with the next write (its idempotency key keeps it to one write).
    this.state = this.state === "unsaved" ? "unsaved" : "saving";
    clearTimeout(this.timer);
    this.timer = setTimeout(() => void this.flush(), this.delay);
  }

  /** Writes now whatever isn't written yet, and waits for it (and for anything typed meanwhile). */
  async flush(): Promise<void> {
    clearTimeout(this.timer);
    while (this.running) await this.running;
    if (!this.buffer.dirty) return;
    this.running = this.run().finally(() => {
      this.running = null;
    });
    await this.running;
  }

  /**
   * Writes now what isn't written yet (as `flush`), and says whether everything typed is saved: false when something is
   * held by a refusal, in conflict, or not written (the assistant's pointed turn waits on it, M22-C).
   */
  async saved(): Promise<boolean> {
    await this.flush();
    return !this.unsaved;
  }

  /** After "Not saved": sends the batch again (with its idempotency key), then the rest. */
  async retry(): Promise<void> {
    while (this.running) await this.running;
    this.state = "saving";
    this.changed();
    this.running = this.run().finally(() => {
      this.running = null;
    });
    await this.running;
  }

  private async run(): Promise<void> {
    for (let rounds = 0; rounds < 8; rounds++) {
      const batch = this.buffer.retry() ?? this.buffer.take();
      if (batch === null) break;
      this.state = "saving";
      this.changed();
      try {
        const result = await this.api.call(
          "entries.update",
          {
            entry: this.target.entry,
            locale: this.target.locale,
            ...(this.target.changeset ? { changeset: this.target.changeset } : { target: "shared" }),
            ...toPatch(batch.changes),
            baseRevision: batch.baseRevision,
          },
          { idempotencyKey: batch.idempotencyKey },
        );
        this.noteConflicts(this.buffer.succeeded(fieldsOf(result.entry.fields), result.entry.sys.revision));
        this.sys = result.entry.sys;
        this.markers = readMarkers(result.draft?.conflicts);
        this.warnings = result.warnings;
        this.savedAt = result.entry.sys.updatedAt;
      } catch (error) {
        if (isConflict(error)) {
          if (!(await this.settle())) return;
          continue;
        }
        if (isTransient(error)) {
          this.failed();
          return;
        }
        // Refused. Over a draft that moved since the batch's revision the refusal may be about a stale view (an item
        // someone else removed): read it again and rebase, as for a conflict. Otherwise what it names is held.
        let now: Entry | null = null;
        try {
          now = await this.read();
        } catch (readError) {
          if (isTransient(readError)) {
            this.failed();
            return;
          }
        }
        if (now !== null && now.sys.revision > batch.baseRevision) {
          this.sys = now.sys;
          this.noteConflicts(this.buffer.conflicted(fieldsOf(now.fields), now.sys.revision));
          continue;
        }
        this.refused(error, batch.changes);
      }
    }
    this.state = this.buffer.dirty ? (this.buffer.inflight ? "unsaved" : "saving") : "saved";
    if (this.state === "saved") this.updateState();
    if (this.buffer.pending.length > 0 && !this.disposed) this.schedule();
    this.changed();
  }

  private failed(): void {
    this.buffer.failed();
    this.state = "unsaved";
    this.changed();
  }

  /**
   * Holds what a refusal names: problems' pointers (`/set/{path}`, `/unset/…`, `/ops/{i}`, and index-based ones under
   * `/fields`) matched to the batch's changes; a refusal that names none of them (a closed changeset, someone's blocking
   * lease, a permission) holds the whole batch. Each held change keeps its value in the form, with the core's message.
   */
  private refused(error: unknown, changes: readonly Change[]): void {
    const code = isAroniaError(error) ? error.code : "error";
    const reason = isAroniaError(error) ? (error.reason ?? null) : null;
    const detail = error instanceof Error ? error.message : String(error);
    // The core counts an index-based pointer's items in the draft with the batch applied (ops first, then values, outer
    // paths first), so that is the view its positions are read against.
    const sentView = applyAsPatch(this.buffer.server, changes, this.buffer.shape);
    const named = new Map<number, string>();
    const opIndex = changes.flatMap((c, i) => (c.kind === "op" ? [i] : []));
    for (const problem of isAroniaError(error) ? error.fieldErrors : []) {
      const pointer = problem.pointer ?? "";
      const parts = pointer.split("/").slice(1).map(unescapePointer);
      let path: string | null = null;
      let index: number | null = null;
      if ((parts[0] === "set" || parts[0] === "unset") && parts[1] !== undefined) {
        path = parts[0] === "unset" && /^\d+$/.test(parts[1]) ? null : parts[1];
        if (parts[0] === "unset" && path === null) {
          const unsets = changes.flatMap((c, i) => (c.kind === "unset" ? [i] : []));
          index = unsets[Number(parts[1])] ?? null;
        }
      } else if (parts[0] === "ops" && parts[1] !== undefined) {
        index = opIndex[Number(parts[1])] ?? null;
      } else if (parts[0] === "fields") {
        path = this.locate?.(pointer, sentView) ?? parts[1] ?? null;
      }
      changes.forEach((c, i) => {
        const at = pathOf(c);
        const matches = index === i || (path !== null && (isWithin(path, at) || isWithin(at, path) || (c.kind === "op" && c.op.path === path)));
        if (matches && !named.has(i)) named.set(i, problem.message);
      });
    }
    this.buffer.refuse(new Set(named.keys()), (_, i): Refusal => ({ code, reason, message: named.get(i) ?? detail }));
    this.changed();
  }

  /** Reads the draft again after a conflict; what still applies goes again, the rest is shown on its field. */
  private async settle(): Promise<boolean> {
    let now: Entry;
    try {
      now = await this.read();
    } catch {
      this.failed();
      return false;
    }
    this.noteConflicts(this.buffer.conflicted(fieldsOf(now.fields), now.sys.revision));
    this.sys = now.sys;
    return true;
  }

  private noteConflicts(conflicts: readonly FieldConflict[]): void {
    if (conflicts.length === 0) return;
    this.changed();
    void this.whoChanged(conflicts.map((c) => topOf(c.path))).then((by) => {
      let any = false;
      for (const c of conflicts) {
        const name = by.get(topOf(c.path));
        if (name && this.buffer.conflicts.has(c.path)) {
          this.changedBy.set(c.path, name);
          any = true;
        }
      }
      if (any) this.changed();
    });
  }

  private read(): Promise<Entry> {
    return this.api.call("entries.get", { entry: this.target.entry, locale: this.target.locale, changeset: this.target.changeset });
  }

  /** Who last saved each of these fields in this layer, from the entry's events (newest first). */
  private async whoChanged(fields: readonly string[]): Promise<Map<string, ActorLike>> {
    const out = new Map<string, ActorLike>();
    try {
      const events = await this.api.call("entries.events", { entry: this.target.entry, limit: 25 });
      for (const event of events.items) {
        if (event.type !== "entry.draftSaved" || (event.changeset ?? null) !== this.target.changeset) continue;
        const written = Array.isArray(event.payload["fields"]) ? event.payload["fields"] : [];
        for (const field of fields) {
          if (!out.has(field) && written.includes(field)) out.set(field, event.actor);
        }
      }
    } catch {
      // Without the events the conflict still shows, without a name.
    }
    return out;
  }

  /**
   * The draft read again from outside (a periodic refresh, after a takeover). A read older than what the form has is
   * ignored, so a late answer never rolls the form back; a newer one is taken when nothing is on its way, with what
   * isn't saved rebased on it (a path someone else changed shows both values).
   */
  refreshed(entry: Entry): void {
    if (entry.sys.revision < this.buffer.revision) return;
    this.sys = entry.sys;
    if (entry.sys.conflicts !== undefined) this.markers = readMarkers(entry.sys.conflicts);
    this.noteConflicts(this.buffer.refresh(fieldsOf(entry.fields), entry.sys.revision));
    this.updateState();
    this.changed();
  }

  /**
   * A write to the draft through another operation (restoring a version, resolving a conflict marker): what was typed
   * is written first, no batch goes out while it runs, and then the draft is read again, with whatever was typed
   * meanwhile rebased on it (a path the write changed shows both values). The write gets the revision the form saw.
   */
  async serverWrite<T>(write: (baseRevision: number) => Promise<T>): Promise<T> {
    await this.flush();
    while (this.running) await this.running;
    let release: () => void = () => {};
    const gate = new Promise<void>((resolve) => {
      release = resolve;
    });
    this.running = gate;
    try {
      const result = await write(this.buffer.revision);
      try {
        this.refreshed(await this.read());
      } catch {
        // Not read now: the next refresh brings it (and an answer older than the form's is ignored).
      }
      return result;
    } finally {
      this.running = null;
      release();
      if (this.buffer.pending.length > 0 && !this.disposed) this.schedule();
      this.changed();
    }
  }

  dispose(): void {
    this.disposed = true;
    clearTimeout(this.timer);
  }
}

