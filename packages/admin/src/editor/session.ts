// One open form's saving (docs/spec/13-admin.md#saving): changes are written about a second after typing stops, at once
// on blur, navigation and leaving the tab, as entries.update patches with only the changed paths, the revision the form
// last saw and an idempotency key. Whenever the form takes a newer state of the draft (an answer, a read after a
// conflict, a periodic refresh) what isn't saved yet is rebased on it: a path someone else changed shows both values.
// A refusal keeps the typed values in the form, held, with what the core said; the rest of the batch goes on. It holds
// no rule: what the core answers (warnings, refusals) is what the form shows.
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import { isAroniaError, type JsonValue } from "@aronia-cms/client";
import { isObject, type JsonObject } from "../model/diff.js";
import { isTransient, neverPublished, whereIs } from "../model/onlyIn.js";
import { sameId, type ActorLike } from "../model/review.js";
import {
  applyAsPatch,
  applyChanges,
  EditBuffer,
  getAt,
  isInside,
  isRemovalAt,
  isWithin,
  itemPath,
  opKey,
  pathOf,
  same,
  setAt,
  sidesOf,
  toPatch,
  topOf,
  type Batch,
  type Change,
  type FieldConflict,
  type Held,
  type KeptChange,
  type ListOp,
  type Refusal,
  type Shape,
} from "../model/patch.js";
import { merge, writesTo, type Write } from "../model/undo.js";
import type { Lease } from "./lease.js";

export type Entry = AuthoringResult<"entries.get">;
export type Sys = Entry["sys"];
export type Warning = AuthoringResult<"entries.update">["warnings"][number];

/** A problem placed on a field, or an item, of this locale's form. */
export interface PlacedProblem {
  path: string;
  warning: Warning;
}

/** The save state the header shows: `attention` while a refused change or a conflict waits for the person. */
export type SaveState = "saved" | "saving" | "unsaved" | "attention";

/** A conflict shown on its field: yours, theirs, and who changed it (when the entry's events tell). */
export interface ConflictView extends FieldConflict {
  by: ActorLike | null;
  /** Nobody wrote over it: the text came from a changeset that closed, and the draft here has another. */
  elsewhere: boolean;
}

/**
 * A conflict marker a publish left on the draft (docs/spec/03-content-model.md#three-kinds-of-state-per-part): the field changed on both
 * sides, the published version the draft's value was based on (`base`) and the one that changed it (`published`), the
 * published value now (`theirs`) and the draft's (`mine`). One that names a `changeset` has that changeset's value as
 * `theirs`: the entry's edits were moved out of it. Resolved per field with drafts.resolveConflicts.
 */
export interface Marker {
  field: string;
  base: string | null;
  published: string | null;
  theirs: JsonValue;
  mine: JsonValue;
  at: string | null;
  locale: string | null;
  changeset: string | null;
}

/** Markers as entries.get (`sys.conflicts`) and write results (`draft.conflicts`) carry them. */
export function readMarkers(value: readonly JsonValue[] | null | undefined): Marker[] {
  const out: Marker[] = [];
  for (const m of value ?? []) {
    if (!isObject(m) || typeof m["field"] !== "string") continue;
    const text = (v: JsonValue | undefined) => (typeof v === "string" ? v : null);
    out.push({ field: m["field"], base: text(m["base"]), published: text(m["published"]), theirs: m["theirs"] ?? null, mine: m["mine"] ?? null, at: text(m["at"]), locale: text(m["locale"]), changeset: text(m["changeset"]) });
  }
  return out;
}

/** What the person chooses where someone else saved over what they typed: a side, both, or what the field holds since. */
export type Choice = "mine" | "theirs" | "both" | "typed";

/** Whether a value holds nothing anyone would miss. */
function isEmpty(value: JsonValue | undefined): boolean {
  if (value === null || value === undefined) return true;
  if (typeof value === "string") return value.trim() === "";
  if (Array.isArray(value)) return value.length === 0;
  return isObject(value) && value["type"] === "doc" && !/"type":"(text|component)"/.test(JSON.stringify(value));
}

/** The reasons a refusal has when the changeset takes no more of the entry's edits: it closed, or the entry was taken out of it. */
export const CLOSED_REASONS: readonly (string | null)[] = ["changesetNotOpen", "takenOut", "changesetSent"];

/** The reason of a refusal where the layer has nothing of the entry any more, and another has (`foundIn`). */
export const ELSEWHERE = "elsewhere";

/** The reason of a refusal because someone else has the lease: the core's, and the form's own once it knows. */
export const LEASED = "draftLeased";

/** Where the form reads and writes: the entry, its locale (null for a type without variants) and the layer. */
export interface EditorTarget {
  entry: string;
  locale: string | null;
  changeset: string | null;
}

/** How long after the last change the form writes. */
export const AUTOSAVE_DELAY_MS = 1000;

/**
 * How long it is at most from one write to the next while the person goes on typing, and how long the first words after a pause
 * wait, in delays. Whoever takes over reads from the last write whether more may come (`useLeased`). The answer also says
 * when someone else took over.
 */
export const LONGEST_WAIT = 5;
export const FIRST_WAIT = 0.5;

/** How long after the last key text that can't be saved goes into the history, while the person is still in its field. */
const KEEP_DELAY_MS = 5000;

/** How often an open form reads the draft again: another editor's saved changes, status, leases. */
export const REFRESH_MS = 30_000;

/** How long an answer that the form's layer has the entry does for the saves that follow it. */
const HERE_MS = 5000;

/** How many earlier states of the draft a session remembers, to tell a page that still shows one. */
const KEPT_STATES = 10;

/** A text value as a page shows it: what the template's whitespace and the browser's no-break spaces don't tell apart. */
function asShown(value: JsonValue | undefined): string {
  return typeof value === "string" ? value.replace(/\u00a0/g, " ").trim() : "";
}

/**
 * The place being edited on the page (docs/spec/13-admin.md#on-the-page). The page keeps the text the edit started from
 * until it ends, whatever is saved meanwhile, so the session remembers what the person sees there.
 */
interface PlaceEdit {
  path: string;
  /** The text the page showed as the edit started, until something typed there is saved. */
  seen: string | null;
  /** The draft's value the edit is based on. */
  start: JsonValue | undefined;
  /** What the form showed there before the edit (a cancel goes back to it). */
  origin: JsonValue | undefined;
  /** Someone else changed the place since: what is typed there is a conflict, never sent over theirs. */
  moved: boolean;
  /** The conflict the place had before the edit, which a cancel puts back. */
  before: FieldConflict | undefined;
  /** The edit ended: what it typed is still based on what the page showed, until the place is edited again. */
  closed: boolean;
}

export interface SessionOptions {
  delay?: number;
  /** The model's shape (which fields are single components), for paths into them. */
  shape?: Shape;
  /** A problem's index-based pointer (`/fields/sections/0/fields/headline`) as the form's path, read against these values (the draft as the core counted in it: the one it answered, or with the refused batch applied). */
  locate?: (pointer: string, values: JsonObject) => string | null;
  /** The first write makes the entry's variant in the target's locale where it has none (a picture described in a new language). */
  addsLocale?: boolean;
  /** Who writes here: text of their own saved elsewhere is told from someone else's by it. */
  me?: string | null;
  /** The note in the history on a text that wasn't chosen, in the person's language. */
  lostNote?: string;
  /** The note in the history on a text typed while someone else had the lease. */
  takenNote?: string;
  /**
   * Whether what is typed may be written into the changeset, read before the first write there: one that was sent for
   * approval gets no entry by typing. It fails where the changeset can't be read, and the text waits, unsaved.
   */
  takes?: (changeset: string, entry: string) => Promise<boolean>;
  /** The page asked as it opened the entry: the layer has it, and what is typed may be written there. */
  opened?: boolean;
  /** Item keys and idempotency keys (tests make them predictable). */
  newKey?: () => string;
  /** A write finished, after the session has its new revision; the keys are the other languages it changed. */
  onWritten?: (otherLocales: readonly string[]) => void;
}

function fieldsOf(value: JsonValue | undefined): JsonObject {
  return isObject(value) ? value : {};
}

/** The conflict codes a re-read can settle. */
function isConflict(error: unknown): boolean {
  return isAroniaError(error) && error.code === "conflict" && (error.reason === "fieldConflict" || error.reason === "revisionMismatch");
}

/** How many pages of events are read for who changed a field: further back it is said without a name. */
export const EVENT_PAGES = 5;

function unescapePointer(segment: string): string {
  return segment.replace(/~1/g, "/").replace(/~0/g, "~");
}

/** Whether a change at one path can change the value at another: they are the same, or one contains the other. */
function touchesPath(changed: string, path: string): boolean {
  if (changed === path) return true;
  if (path.length > changed.length) return path.startsWith(changed) && (path[changed.length] === "." || path[changed.length] === "[");
  return changed.startsWith(path) && (changed[path.length] === "." || changed[path.length] === "[");
}

/** A text that isn't saved, as the history gets it. */
interface Words {
  path: string;
  value: JsonValue;
  /** It goes in the one version with the others, or in one of its own. */
  whole: boolean;
  /** Its place is gone from the draft, so no version can hold it. */
  nowhere: boolean;
}

const NO_CLAIMS: ReadonlyMap<string, Lease> = new Map();
const NO_FIELDS: ReadonlySet<string> = new Set();
const NO_CHANGES: ReadonlySet<number> = new Set();

const wordsKey = ({ path, value }: Pick<Words, "path" | "value">) => JSON.stringify([path, value]);

function cloneJson<T extends JsonValue>(value: T): T {
  return JSON.parse(JSON.stringify(value)) as T;
}

/** What a write's undo carries for restoreTexts: each changed language's version, and the revision of the write undone. */
interface RestoredTexts {
  restoreTexts: { [locale: string]: string | null };
  undoneRevision: number | null;
}

function restoredTextsOf(result: unknown): RestoredTexts | null {
  if (typeof result !== "object" || result === null) return null;
  const undo = (result as { undo?: unknown }).undo;
  if (typeof undo !== "object" || undo === null) return null;
  const input = (undo as { input?: unknown }).input;
  if (typeof input !== "object" || input === null) return null;
  const restore = (input as { restoreTexts?: unknown }).restoreTexts;
  if (typeof restore !== "object" || restore === null || Array.isArray(restore)) return null;
  const out: { [locale: string]: string | null } = {};
  for (const [locale, value] of Object.entries(restore as { [key: string]: unknown })) {
    if (typeof value === "string" || value === null) out[locale] = value;
  }
  const revision = (input as { undoneRevision?: unknown }).undoneRevision;
  return { restoreTexts: out, undoneRevision: typeof revision === "number" && Number.isFinite(revision) ? revision : null };
}

/** Whether a change (or a write the form makes of it) puts a tracked removal's item or value back. */
function putsBack(change: Change | Write, removal: TrackedRemoval): boolean {
  if (change.kind === "op") return change.op.op === "insert" && itemPath(change.op.path, opKey(change.op)) === removal.path;
  // Another component picked in the same place is not the one removed.
  return change.path === removal.path && change.kind === "set" && isObject(change.value) && isObject(removal.item) && change.value["key"] === removal.item["key"];
}

/** What the server said it could not bring back for a write: the languages whose texts are missing. */
function notRestoredOf(result: unknown): string[] {
  if (typeof result !== "object" || result === null) return [];
  const warnings = (result as { warnings?: unknown }).warnings;
  if (!Array.isArray(warnings)) return [];
  const out: string[] = [];
  for (const warning of warnings) {
    if (typeof warning !== "object" || warning === null || (warning as { code?: unknown }).code !== "textsNotRestored") continue;
    const locales = (warning as { locales?: unknown }).locales;
    if (Array.isArray(locales)) for (const locale of locales) if (typeof locale === "string" && !out.includes(locale)) out.push(locale);
  }
  return out;
}

/** A removal the form can put back: its path, the list it is in (null for a single value), the item's key and value, and the languages' versions. */
interface TrackedRemoval {
  /** Tells one removal from another, so a toast closes when its removal is no longer tracked. */
  id: number;
  path: string;
  listPath: string | null;
  key: string | null;
  item: JsonValue;
  beforeKey: string | null;
  afterKey: string | null;
  restoreTexts: { [locale: string]: string | null } | null;
  undoneRevision: number | null;
  settled: boolean;
  /** Its item stood in a change that wasn't sent, so taking it out only changed that one. */
  folded: boolean;
  missing: readonly string[];
}

/** The other languages a write's result changed, from `otherLocales`. */
function otherLocalesOf(result: unknown): string[] {
  if (typeof result !== "object" || result === null) return [];
  const list = (result as { otherLocales?: unknown }).otherLocales;
  if (!Array.isArray(list)) return [];
  return list.flatMap((item) => (typeof item === "object" && item !== null && typeof (item as { locale?: unknown }).locale === "string" ? [(item as { locale: string }).locale] : []));
}

export class EditorSession {
  readonly buffer: EditBuffer;
  sys: Sys;
  state: SaveState = "saved";
  /** The last write's warnings (problems a publish would refuse, `leasedBy`). */
  warnings: readonly Warning[] = [];
  /** The last write's warnings about fields, by the path each named in the draft it answered: an item's stays with the item, wherever it goes since. */
  placedWarnings: readonly PlacedProblem[] = [];
  savedAt: string | null = null;
  /** Changes stamp: every change of what the form shows bumps it. */
  version = 0;
  /** The form can't be written (someone else's lease, no permission). */
  readOnly = false;
  /** It is someone else's lease: what is typed is held in the form and put in the history, and nothing new is sent. */
  takenOver = false;
  /** The top-level fields someone else has claimed, as last heard, with those whose words wait for the person to take the field back. */
  claimed: ReadonlyMap<string, Lease> = NO_CLAIMS;
  /** Fields the person has again, whose words wait until the draft is read: someone else may have written there. */
  private readonly returning = new Set<string>();
  /** Counts each time the lease went or came back. */
  private turn = 0;
  /** The field the person was writing in as the lease went: it takes text until they leave it, or their next words would be lost. */
  goesOn: string | null = null;
  /** Whether the person has changed anything here. */
  typed = false;
  /** Conflict markers publishes left on the draft (shown on their fields until resolved). */
  markers: readonly Marker[] = [];

  /** Where the person chose between two texts, by a button or Done. Something else may settle one, which moves nobody on. */
  readonly decided = new Set<string>();

  private timer: ReturnType<typeof setTimeout> | undefined;
  /** When the first change that isn't sent yet was made. */
  private waitingSince: number | null = null;
  /** When a write last went. */
  private sentAt = Number.NEGATIVE_INFINITY;
  /** Until when nothing is written, as a write's answer said that someone else took over: the form is about to hear it. */
  private yieldsUntil = 0;
  /** `yieldIfTaken` is asking. */
  private yielding = false;
  /** The host refuses what is written under someone else's lease: nothing comes after a takeover. */
  refusesOthers = false;
  private keepTimer: ReturnType<typeof setTimeout> | undefined;
  /** What became of each text that went to the history, and what is on its way there. */
  private readonly fates = new Map<string, "kept" | "refused">();
  private onItsWay: { as: string; outlives: boolean } | null = null;
  /** Whether an entry as read is in someone else's hands (`useLeased`). */
  othersHold: ((sys: Sys) => boolean) | null = null;
  /** The fields someone else has claimed in an entry as read (`useClaims`). */
  othersClaim: ((sys: Sys) => ReadonlySet<string>) | null = null;
  /** The answers to claims under way (`useClaims`), or null: the autosave waits for them a moment. */
  claiming: (() => Promise<unknown> | null) | null = null;
  /** Told which top-level fields hold changes to send, whenever there are new ones (`useClaims`): each is claimed at its first change. */
  onChanging: ((fields: ReadonlySet<string>) => void) | null = null;
  private running: Promise<void> | null = null;
  private readonly listeners = new Set<() => void>();
  /** What reads one field's value, by path: told only when that path (or one around it) changes. */
  private readonly valueListeners = new Map<string, Set<() => void>>();
  private disposed = false;
  private readonly delay: number;
  private readonly locate: SessionOptions["locate"];
  private readonly addsLocale: boolean;
  readonly takes: SessionOptions["takes"];
  /** The layer that has the entry by a write from here. */
  private taken: string | null = null;
  /** The layer that may take what is typed, by the last answer about it. */
  private admits: string | null = null;
  /** Where the entry was by the last answer (`whereIs`), and when that came. */
  private known: { target: EditorTarget; at: number } | null = null;
  /** The page is going away: what is typed is written without asking first. */
  private leaving = false;
  /** Ends the wait for an answer as the page goes away. */
  private hurry: (() => void) | null = null;
  /** The changeset couldn't be read, so nothing was written there: the text is on the screen only. */
  unread = false;
  /** The layer that has the entry, once the form's own has nothing of it (`whereIs`): the form goes on there (`useCarryOn`). */
  foundIn: { changeset: string | null } | null = null;
  readonly me: string | null;
  readonly lostNote: string | undefined;
  readonly takenNote: string | undefined;
  private readonly onWritten: SessionOptions["onWritten"];
  /** The matched-list removal the editor's toast or the open field can undo, with the versions its texts come from. */
  private removal: TrackedRemoval | null = null;
  private removalCount = 0;
  private readonly removalListeners = new Set<() => void>();
  /** Removals whose item waits to be written back with its restoreTexts, by path, until that write is answered. */
  private readonly restores = new Map<string, TrackedRemoval>();
  /** The removals being undone now: each goes on when its field closes or another item is removed. */
  private readonly reversing = new Map<TrackedRemoval, Promise<{ ok: boolean; missing: readonly string[] }>>();
  /** Texts Undo couldn't bring back, shown over the field that undid a removal. */
  undoLostIn: readonly string[] = [];
  /** Texts a choice has put in the history already, by path: where the next one couldn't be kept, choosing again keeps only that. */
  private readonly kept = new Map<string, JsonValue[]>();
  private readonly choosing = new Set<string>();
  /** Who last changed a conflicting path's field, by path. */
  private readonly changedBy = new Map<string, { actor: ActorLike; theirs: JsonValue | undefined }>();
  private readonly elsewhere = new Set<string>();
  private place: PlaceEdit | null = null;
  /** The draft as it was before the last reads that changed it. */
  private earlier: JsonObject[] = [];

  constructor(
    readonly api: AuthoringClient,
    /** Where the form reads and writes: another layer once its changeset closed (`moveTo`). */
    public target: EditorTarget,
    entry: Entry,
    options: SessionOptions = {},
  ) {
    this.buffer = new EditBuffer(fieldsOf(entry.fields), entry.sys.revision, options.newKey, options.shape);
    this.sys = entry.sys;
    this.markers = readMarkers(entry.sys.conflicts);
    this.delay = options.delay ?? AUTOSAVE_DELAY_MS;
    this.locate = options.locate;
    this.addsLocale = options.addsLocale === true;
    this.takes = options.takes;
    if (options.opened === true) {
      this.known = { target, at: 0 };
      this.admits = target.changeset;
    }
    this.me = options.me ?? null;
    this.lostNote = options.lostNote;
    this.takenNote = options.takenNote;
    this.onWritten = options.onWritten;
  }

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  };

  subscribeValue = (path: string, listener: () => void): (() => void) => {
    let set = this.valueListeners.get(path);
    if (!set) {
      set = new Set();
      this.valueListeners.set(path, set);
    }
    set.add(listener);
    return () => {
      const current = this.valueListeners.get(path);
      if (!current) return;
      current.delete(listener);
      if (current.size === 0) this.valueListeners.delete(path);
    };
  };

  getVersion = (): number => this.version;

  /**
   * Tells listeners something changed. `changedAt` is the path whose value changed when only one did (its descendants
   * and the paths around it follow); omitted or null tells every path's reader, since a state change may come with any
   * part of the draft changed (a save's answer, a refresh, Undo).
   */
  private changed(changedAt?: string | readonly string[] | null): void {
    this.followOthers();
    this.version++;
    for (const listener of this.listeners) listener();
    const paths = typeof changedAt === "string" ? [changedAt] : Array.isArray(changedAt) ? changedAt : null;
    for (const [path, listeners] of this.valueListeners) {
      if (paths === null || paths.some((at) => touchesPath(at, path))) for (const listener of listeners) listener();
    }
  }

  private cache: { server: JsonObject; inflight: unknown; pending: unknown; held: unknown; typed: readonly unknown[]; values: JsonObject } | null = null;

  /** What the form shows (computed again only when the buffer changed). */
  get values(): JsonObject {
    const b = this.buffer;
    const c = this.cache;
    // (Conflicts come and go in place: what was typed over them is what the form shows of them.)
    const typed = [...b.conflicts.values()].flatMap((over): unknown[] => (over.gone ? [] : over.typed ? [over.typed] : over.stays ? [over] : []));
    if (c && c.server === b.server && c.inflight === b.inflight && c.pending === b.pending && c.held === b.held && c.typed.length === typed.length && c.typed.every((one, i) => one === typed[i])) return c.values;
    const values = b.local();
    this.cache = { server: b.server, inflight: b.inflight, pending: b.pending, held: b.held, typed, values };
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

  /** Whether anything typed at or inside a path isn't saved. */
  unsavedAt(path: string): boolean {
    const { inflight, pending, held, conflicts } = this.buffer;
    return [...(inflight?.changes ?? []), ...pending, ...held.map((h) => h.change)].map(pathOf).concat([...conflicts.keys()]).some((at) => isWithin(at, path));
  }

  /** A conflict at a path. */
  conflictAt(path: string): ConflictView | undefined {
    const c = this.buffer.conflicts.get(path);
    return c ? { ...c, by: this.writerOf(c), elsewhere: this.elsewhere.has(path) } : undefined;
  }

  /** Who wrote theirs, where that is known of the text there now. */
  private writerOf(c: FieldConflict): ActorLike | null {
    const by = this.changedBy.get(c.path);
    return by && same(by.theirs, c.theirs) ? by.actor : null;
  }

  /** Every conflict, in the order they came. */
  conflictList(): ConflictView[] {
    return [...this.buffer.conflicts.values()].map((c) => ({ ...c, by: this.writerOf(c), elsewhere: this.elsewhere.has(c.path) }));
  }

  /** Changes the core refused, held: at a path (a value there, or a list operation on the list there), or all. */
  heldAt(path?: string): Held[] {
    if (path === undefined) return this.buffer.held;
    return this.buffer.held.filter((h) => pathOf(h.change) === path || (h.change.kind === "op" && h.change.op.path === path));
  }

  /**
   * What Undo changes tracks, while a field is open over the page: where, by top field what it would hold without the
   * person's changes (`was`) and what it showed last, the places with something unsaved from before, and the draft
   * before what is read next (with the person's batch in it once that is written). `others` is `was` told by the drafts
   * alone, which a conflict goes by: a change both made is the person's to undo in `was`, someone else's in `others`.
   */
  private undoing: { paths: readonly string[]; fields: Map<string, { was: JsonValue | undefined; others: JsonValue | undefined; last: JsonValue | undefined }>; unsaved: ReadonlySet<string>; draft: JsonObject } | null = null;

  /**
   * Starts (or, with the field widened to what is around it, goes on) keeping what Undo changes takes back, at these
   * paths and inside them. Null ends it.
   */
  trackUndo(paths: readonly string[] | null): void {
    if (paths === null) {
      const tracked = this.undoing !== null;
      this.undoing = null;
      this.endRemoval();
      this.undoLostIn = [];
      // A row that was there only for Undo to bring its value back goes now.
      if (tracked) this.changed(null);
      return;
    }
    if (this.undoing === null) {
      this.endRemoval();
      this.undoLostIn = [];
    }
    this.undoing = {
      fields: new Map(),
      draft: this.buffer.server,
      unsaved: new Set([...(this.buffer.inflight?.changes ?? []), ...this.buffer.pending].map(pathOf)),
      ...this.undoing,
      paths,
    };
    const { fields } = this.undoing;
    for (const top of paths.map(topOf)) if (!fields.has(top)) fields.set(top, { was: this.values[top], others: this.values[top], last: this.values[top] });
    this.changed(null);
  }

  /** What changed that isn't the person's (another's save read, a refused change from before) goes into what Undo goes back to. */
  private followOthers(): void {
    if (this.undoing === null) return;
    const { paths, fields, unsaved, draft } = this.undoing;
    const { values } = this;
    // Only those from before: what was refused since isn't in `was` to begin with.
    const refused = this.buffer.held.filter((h) => !h.change.back && unsaved.has(pathOf(h.change)) && paths.some((p) => isWithin(pathOf(h.change), p)));
    const without = refused.length > 0 ? this.buffer.withoutHeld(new Set(refused)) : null;
    for (const [top, f] of fields) {
      // Others' changes come with a newer draft; without one, the form only sorted its own changes again.
      if (this.buffer.server !== draft) {
        // Theirs in what the person put in themselves goes back to the draft: what they typed there since isn't in it.
        f.was = merge(this.buffer.shape, top, f.last, f.was, values[top], "theirs", false, this.buffer.server[top]);
        f.others = merge(this.buffer.shape, top, draft[top], f.others, this.buffer.server[top], "theirs", true);
        // Behind what was typed over a conflict the form doesn't show theirs change again.
        for (const c of this.buffer.conflicts.values()) {
          if (!(c.typed || c.stays) || c.gone || topOf(c.path) !== top) continue;
          const theirs = getAt(this.buffer.server, c.path, this.buffer.shape);
          if (!same(getAt(draft, c.path, this.buffer.shape), theirs)) f.was = setAt({ [top]: f.was ?? null }, c.path, theirs ?? null, this.buffer.shape)[top];
        }
      }
      f.last = values[top];
      if (without) {
        f.was = merge(this.buffer.shape, top, f.last, f.was, without[top], "ours");
        f.others = merge(this.buffer.shape, top, f.last, f.others, without[top], "ours");
      }
    }
    this.undoing.draft = this.buffer.server;
  }

  /** A change of the person's own: what the fields show after it is theirs to undo. */
  private own(change: () => void): void {
    this.followOthers();
    change();
    for (const [top, f] of this.undoing?.fields ?? []) f.last = this.values[top];
  }

  /** The batch was answered: what the core made of the values in it is still the person's, not another's change. */
  private ownAnswered(sent: readonly Change[], answer: JsonObject): void {
    if (this.undoing === null) return;
    const view = this.buffer.over(answer);
    const written = sent.filter((c) => c.kind !== "op" || c.op.op === "insert").map(pathOf);
    // The batch is in the draft now, its values as the core made them: only what differs from that is others'.
    let draft = applyChanges(this.undoing.draft, sent, this.buffer.shape);
    for (const path of written) {
      const value = getAt(answer, path, this.buffer.shape);
      if (value !== undefined) draft = setAt(draft, path, value, this.buffer.shape);
    }
    this.undoing.draft = draft;
    for (const [top, f] of this.undoing.fields) {
      // Only what the batch wrote: the rest of the answer may hold someone else's changes.
      let now: JsonObject = { [top]: f.last ?? null };
      for (const path of written) {
        const value = getAt(view, path, this.buffer.shape);
        if (topOf(path) === top && value !== undefined) now = setAt(now, path, value, this.buffer.shape);
      }
      f.was = merge(this.buffer.shape, top, f.last, f.was, now[top], "ours");
      f.others = merge(this.buffer.shape, top, f.last, f.others, now[top], "ours");
      f.last = now[top];
    }
  }

  /** What Undo changes would write: the person's own changes since the field opened, back to what it would hold without them. */
  private undoWrites(): Write[] {
    return [...(this.undoing?.fields ?? [])].flatMap(([top, f]) => writesTo(this.buffer.shape, top, this.values[top], f.was));
  }

  private undoable: { version: number; can: boolean } | null = null;

  /** Whether there is something of the person's to undo (or a change of theirs that waits for a choice), and the form can be written. */
  get canUndo(): boolean {
    if (this.undoing === null || this.readOnly || this.undoing.paths.some((p) => this.isClaimed(p))) return false;
    if (this.undoable?.version !== this.version) {
      const at = (path: string) => this.undoing!.paths.some((p) => isWithin(path, p));
      const waiting = this.buffer.held.some((h) => at(pathOf(h.change))) || [...this.buffer.conflicts.keys()].some(at);
      const was = Object.fromEntries([...this.undoing.fields].map(([top, f]) => [top, f.was ?? null]));
      const waits = waiting || this.buffer.takesBack(this.undoing.paths, was, this.undoing.unsaved);
      this.undoable = { version: this.version, can: waits || this.undoWrites().length > 0 };
    }
    return this.undoable.can;
  }

  /**
   * Whether Undo changes would put something back at or inside this path (the field open over the page, or the item it
   * was widened to). A reference with no target stays shown while this is true, so Undo can still bring it back.
   */
  canUndoAt(path: string): boolean {
    if (this.undoing === null || !this.canUndo) return false;
    return this.undoing.paths.some((p) => isWithin(path, p) || isWithin(p, path));
  }

  /**
   * Records a matched-list removal so Undo can put it back: the item or single component, its place, and later the
   * versions the core names for the other languages. Returns true when the editor's toast should offer the Undo; while
   * a field is open over the page, that field's own Undo uses it instead.
   */
  trackRemoval(path: string, item: JsonValue, listPath: string | null = null, key: string | null = null): boolean {
    let beforeKey: string | null = null;
    let afterKey: string | null = null;
    if (listPath !== null && key !== null) {
      const list = getAt(this.values, listPath, this.buffer.shape);
      const keys = Array.isArray(list) ? list.flatMap((one) => (isObject(one) && typeof one["key"] === "string" ? [one["key"]] : [])) : [];
      const at = keys.indexOf(key);
      beforeKey = at > 0 ? keys[at - 1]! : null;
      afterKey = at >= 0 && at + 1 < keys.length ? keys[at + 1]! : null;
    }
    this.setRemoval({
      id: ++this.removalCount,
      path,
      listPath,
      key,
      item: cloneJson(item),
      beforeKey,
      afterKey,
      restoreTexts: null,
      undoneRevision: null,
      settled: false,
      folded: this.buffer.holdsUnsent(path),
      missing: [],
    });
    return this.undoing === null;
  }

  /** Whether the removal just made can be undone now (the editor's toast or an open field). */
  get canUndoRemoval(): boolean {
    return this.removal !== null && !this.readOnly;
  }

  /** The tracked removal's id, 0 when there is none. */
  get currentRemovalId(): number {
    return this.removal?.id ?? 0;
  }

  /** Told whenever the tracked removal is set or ends. */
  onRemovalChange(listener: () => void): () => void {
    this.removalListeners.add(listener);
    return () => {
      this.removalListeners.delete(listener);
    };
  }

  private setRemoval(removal: TrackedRemoval | null): void {
    if (removal === null && this.removal === null) return;
    this.removal = removal;
    for (const listener of this.removalListeners) listener();
  }

  /** Ends the removal Undo offered now: closing its toast, a later removal, or leaving the field. */
  endRemoval(): void {
    if (this.removal !== null && this.reversing.has(this.removal)) return;
    this.setRemoval(null);
  }

  /** Whether a change takes a tracked removal's item out: by itself, as the whole item written over, or within what held it. */
  private takesOut(c: Change, removal: TrackedRemoval): boolean {
    if (isRemovalAt(c, removal.path)) return true;
    if (c.kind === "op") return removal.folded && c.op.op === "insert" && isInside(removal.path, pathOf(c));
    return (removal.key !== null && c.path === removal.path) || (removal.folded && isInside(removal.path, c.path));
  }

  /** The versions from the write result that carried a tracked removal, and the languages it couldn't bring back. */
  private noteWriteResult(batch: Batch, result: AuthoringResult<"entries.update">): void {
    for (const removal of new Set([...(this.removal === null ? [] : [this.removal]), ...this.reversing.keys()])) {
      // Its removal may still wait: an earlier change of the same item says nothing about it.
      if (removal.settled || this.buffer.pending.some((c) => isRemovalAt(c, removal.path)) || !batch.changes.some((c) => this.takesOut(c, removal))) continue;
      const restored = restoredTextsOf(result);
      removal.restoreTexts = restored?.restoreTexts ?? {};
      removal.undoneRevision = restored?.undoneRevision ?? null;
      removal.settled = true;
    }
    for (const [path, removal] of this.restores) {
      if (!batch.changes.some((c) => putsBack(c, removal))) continue;
      removal.missing = notRestoredOf(result);
      this.undoLostIn = removal.missing;
      this.restores.delete(path);
      // The undo is written: closing the toast or leaving the removal to the next claim read.
      if (this.removal === removal) this.setRemoval(null);
    }
  }

  /** Whether these changes include only the removal of the tracked item in its field. */
  private removalOnlyChange(batch: Batch, removal: TrackedRemoval): boolean {
    const field = topOf(removal.path);
    const inField = batch.changes.filter((c) => topOf(pathOf(c)) === field);
    return inField.length > 0 && inField.every((c) => isRemovalAt(c, removal.path));
  }

  /** The field a warning's pointer is in, or null when it names no top field. */
  private static warningField(path: string | null | undefined): string | null {
    if (path === null || path === undefined || !path.startsWith("/fields/")) return null;
    const rest = path.slice("/fields/".length);
    const end = rest.search(/[.\[/]/);
    return end < 0 ? rest : rest.slice(0, end);
  }

  /**
   * The warnings the form shows: `textsLost` from the removal this toast offers Undo for is left out, since the toast
   * already says the removal and offers to take it back. A warning about another field stays; if the same write
   * changed anything else in the same field, nothing there is hidden because the warning doesn't say which item.
   */
  private visibleWarnings(batch: Batch, warnings: readonly Warning[]): readonly Warning[] {
    const removal = this.removal;
    if (removal === null || !this.removalOnlyChange(batch, removal)) return warnings;
    const field = topOf(removal.path);
    return warnings.filter((w) => !(w.code === "textsLost" && EditorSession.warningField(w.path) === field));
  }

  /** Whether a tracked removal is still waiting in the buffer and has not gone to the host. */
  private isUnsentRemoval(removal: TrackedRemoval): boolean {
    const waiting = this.buffer.pending.some((c) => isRemovalAt(c, removal.path));
    const sent = (this.buffer.inflight?.changes ?? []).some((c) => isRemovalAt(c, removal.path));
    return waiting && !sent;
  }

  /** Takes an unsent removal back locally: nothing has gone to the host. */
  private takeBackUnsent(removal: TrackedRemoval): void {
    if (removal.listPath !== null && removal.key !== null && isObject(removal.item)) {
      if (!this.buffer.takeBackRemoval(removal.listPath, removal.key, removal.item)) return;
    } else {
      if (!this.buffer.takeBackValueRemoval(removal.path, removal.item)) return;
    }
    this.changed(removal.path);
    this.state = this.buffer.dirty ? "saving" : "saved";
    if (this.buffer.pending.length > 0) this.schedule();
    else this.updateState();
  }

  /**
   * Undoes the matched-list removal the editor announced: unsent or waiting for a retry, it is taken back locally;
   * if it is unknown whether it landed, the idempotent write is retried to get its result. Then the item is inserted
   * again at its place with the versions from the result. What was typed later in other items stays. Returns whether
   * it worked, and the languages whose texts couldn't come back. When it didn't, the removal stays tracked, and
   * undoing it again goes on from there.
   */
  undoRemoval(): Promise<{ ok: boolean; missing: readonly string[] }> {
    const { removal } = this;
    if (removal === null || this.readOnly) return Promise.resolve({ ok: false, missing: [] });
    const under = this.reversing.get(removal);
    if (under !== undefined) return under;
    const run = this.reverse(removal)
      .then((ok) => {
        if (ok && this.removal === removal) this.setRemoval(null);
        if (!ok) this.changed(null);
        return { ok, missing: removal.missing };
      })
      .finally(() => this.reversing.delete(removal));
    this.reversing.set(removal, run);
    return run;
  }

  private async reverse(removal: TrackedRemoval): Promise<boolean> {
    // Unsent: take it back locally, nothing goes to the host.
    if (this.isUnsentRemoval(removal)) {
      this.takeBackUnsent(removal);
      return true;
    }
    while (!removal.settled && this.running !== null) await this.running;
    if (!removal.settled) {
      const sent = (this.buffer.inflight?.changes ?? []).some((c) => this.takesOut(c, removal));
      if (sent && this.unsure) {
        // Nobody knows whether it landed: the idempotent write is tried again to learn it.
        await this.retry();
        if (!removal.settled) return false;
      } else if (this.buffer.takeBackFailedRemoval(removal.path)) {
        // The write answered with an error and waits for a retry, or is held: drop its removal so it is never sent again.
        this.changed(removal.path);
        if (this.buffer.pending.length > 0) this.schedule();
        else this.updateState();
        return true;
      } else if (removal.folded && !sent) {
        // The item was never sent: it goes back into the form, and no other language had it.
        this.putBack(removal);
        this.schedule();
        return true;
      } else return false;
    }
    const { path } = removal;
    // An undo that waited and was discarded is made again.
    if (this.restores.get(path) === removal && this.unsavedAt(path)) this.buffer.releaseHeld(path);
    else {
      const there = getAt(this.values, path, this.buffer.shape);
      if (there !== undefined && there !== null) {
        // Someone put it back, or something else in its place, meanwhile: theirs stays.
        this.restores.delete(path);
        return isObject(there) && isObject(removal.item) && there["key"] === removal.item["key"];
      }
      this.restores.set(path, removal);
      this.putBack(removal);
    }
    this.schedule();
    await this.flush();
    if (this.undoing !== null) for (const [top, f] of this.undoing.fields) f.was = f.last = this.values[top];
    if (this.restores.get(path) !== removal) return true;
    // Someone else put it back meanwhile, so there was nothing to write.
    if (this.unsavedAt(path) || getAt(this.buffer.server, path, this.buffer.shape) === undefined) return false;
    this.restores.delete(path);
    return true;
  }

  /** Shows a removed item or value again, at its place, as a change to be written. */
  private putBack(removal: TrackedRemoval): void {
    if (removal.listPath !== null && removal.key !== null && isObject(removal.item)) {
      const list = getAt(this.values, removal.listPath, this.buffer.shape);
      const keys = Array.isArray(list) ? list.flatMap((one) => (isObject(one) && typeof one["key"] === "string" ? [one["key"]] : [])) : [];
      const anchor: { before?: string; after?: string } =
        removal.afterKey !== null && keys.includes(removal.afterKey) ? { before: removal.afterKey }
        : removal.beforeKey !== null && keys.includes(removal.beforeKey) ? { after: removal.beforeKey }
        : keys.length > 0 ? { after: keys[keys.length - 1]! } : {};
      this.buffer.op({ op: "insert", path: removal.listPath, value: removal.item, ...anchor }, true);
    } else {
      this.buffer.set(removal.path, removal.item, false, true);
    }
    this.changed(removal.path);
  }

  /**
   * Takes back what the person changed since the field opened, and nothing else: what isn't saved goes, and what is
   * saved is written back. Nothing is taken back when there is nothing of the person's to undo. Returns what changed in
   * the form.
   */
  undo(): Write[] {
    if (this.undoing === null || this.readOnly || !this.canUndo) return [];
    const { paths, fields } = this.undoing;
    if (this.place?.closed) this.place = null;
    this.undoLostIn = [];
    const back = [...this.buffer.undo(paths, Object.fromEntries([...fields].map(([top, f]) => [top, f.was ?? null])), this.undoing.unsaved, () => this.undoWrites())];
    // The field's Undo puts a removed item back through the same versions the editor's toast uses.
    const { removal } = this;
    if (removal !== null && back.some((w) => putsBack(w, removal))) this.restores.set(removal.path, removal);
    for (const [top, f] of fields) f.was = f.last = this.values[top];
    if (this.buffer.pending.length > 0) this.schedule();
    else this.updateState();
    this.changed();
    return back;
  }

  /** Whether a change at a path is taken: also in the field the person was writing in as someone else took over. */
  private mayType(path: string): boolean {
    return !this.locked(path) || (this.goesOn !== null && isWithin(path, this.goesOn));
  }

  /** Whether someone else has claimed the field a path is in. */
  isClaimed(path: string): boolean {
    return this.claimed.has(topOf(path));
  }

  /** Whether nothing can be decided or sent at a path: the form is read-only, or its field is someone else's. */
  private locked(path: string): boolean {
    return this.readOnly || this.isClaimed(path);
  }

  /** Whether what is typed at a path waits: someone else has the form or the field, or the draft isn't read since they had it. */
  private waits(path: string): boolean {
    return this.takenOver || this.isClaimed(path) || this.returning.has(topOf(path));
  }

  /** Sets a value at a path; written about a second later (or on blur). */
  set(path: string, value: JsonValue, unset = false): void {
    if (!this.mayType(path)) return;
    this.typed = true;
    if (this.place?.closed && this.place.path === path) this.place = null;
    this.own(() => this.buffer.set(path, value, unset));
    this.schedule();
    this.changed(path);
  }

  /** Sets several values as one change (the title and the slug made from it): one notification, one autosave timer. */
  setMany(changes: readonly { path: string; value: JsonValue; unset?: boolean }[]): void {
    if (!changes.some((c) => this.mayType(c.path))) return;
    // (A slug someone else has claimed doesn't follow the title.)
    changes = changes.filter((c) => this.mayType(c.path));
    this.typed = true;
    for (const c of changes) if (this.place?.closed && this.place.path === c.path) this.place = null;
    this.own(() => {
      for (const c of changes) this.buffer.set(c.path, c.value, c.unset ?? false);
    });
    this.schedule();
    this.changed(changes.map((c) => c.path));
  }

  /** A list operation (insert, move, remove); written about a second later. */
  op(op: ListOp): void {
    if (!this.mayType(op.path)) return;
    this.typed = true;
    this.own(() => this.buffer.op(op));
    this.schedule();
    this.changed(op.path);
  }

  /**
   * Decides a conflict. What isn't chosen is in the history first, in the name of who wrote it: theirs is, as the core writes
   * over someone else's draft; yours, and what you saved elsewhere, is put there here. False when the texts changed meanwhile,
   * so the person sees them before they choose. Throws when a text couldn't be kept: nothing has changed then, and
   * choosing again tries again.
   */
  async choose(path: string, choice: Choice): Promise<boolean> {
    const c = this.buffer.conflicts.get(path);
    if (!c || this.choosing.has(path) || (this.locked(path) && choice !== "theirs")) return false;
    this.choosing.add(path);
    try {
      await this.keepLost(c, choice);
    } finally {
      this.choosing.delete(path);
    }
    if (this.disposed || this.buffer.conflicts.get(path) !== c) return false;
    this.kept.delete(path);
    if (choice === "mine") this.keepMine(path);
    else if (choice === "both") this.keepBoth(path);
    else if (choice === "typed") this.keepTyped(path);
    else this.takeTheirs(path);
    return true;
  }

  /** Puts a version in the history: the draft with these values, or as it was written. */
  private checkpoint(more: { set: JsonObject; note?: string } | { asWritten: true }, keepalive = false): Promise<unknown> {
    const { entry, locale, changeset } = this.target;
    return this.api.call("drafts.checkpoint", { entry, ...(locale === null ? {} : { locale }), ...(changeset ? { changeset } : { target: "shared" }), ...more }, keepalive ? { keepalive } : {});
  }

  /**
   * What was typed and isn't saved: what was taken out holds no words. Where the person typed on over a conflict there are
   * two texts of one place, and a version holds one, so the first is a version of its own.
   */
  private words(): Words[] {
    const found = new Map<string, Words & { met: boolean }>();
    const add = (path: string, value: JsonValue | undefined, met: boolean, whole = true, nowhere = false) => {
      if (value !== undefined && !isEmpty(value)) found.set(wordsKey({ path, value }), { path, value, met, whole, nowhere });
    };
    for (const c of this.buffer.unsavedChanges()) {
      if (c.kind === "op") {
        if (c.op.op === "insert") add(c.op.path, this.valueAt(c.op.path), false);
        continue;
      }
      const met = this.buffer.conflicts.get(c.path);
      if (met && !met.op) {
        const typed = met.typed && !met.typed.unset ? met.typed.value : undefined;
        if (!met.unset) add(c.path, sidesOf(met)?.pick("mine") ?? met.mine, true, typed === undefined, met.gone === true);
        if (typed !== undefined) add(c.path, typed, true, true, met.gone === true);
      } else if (c.kind === "set") add(c.path, this.valueAt(c.path), false);
    }
    const all = [...found.values()];
    return all.flatMap(({ met, ...w }) => {
      const around = w.whole ? all.find((a) => a.whole && a.path !== w.path && isWithin(w.path, a.path)) : undefined;
      if (around === undefined) return [w];
      // What the form shows around it has it in it. A conflict's text isn't what the form shows.
      return met || around.met ? [{ ...w, whole: false }] : [];
    });
  }

  /** Those that someone else's lease or claim keeps from being saved. */
  private heldWords(): Words[] {
    return this.words().filter((w) => this.takenOver || this.isClaimed(w.path));
  }

  /** Whether everything typed in a field that isn't saved is in the history. */
  isInHistory(field: string): boolean {
    const words = this.words().filter((w) => isWithin(w.path, field));
    return words.length > 0 && words.every((w) => this.fates.get(wordsKey(w)) === "kept");
  }

  /** Whether everything typed that isn't saved is in the history. */
  get inHistory(): boolean {
    const words = this.words();
    return words.length > 0 && words.every((w) => this.fates.get(wordsKey(w)) === "kept");
  }

  /** The places whose words the history can't take, once all the others are there. */
  get notInHistory(): string[] {
    const words = this.words();
    const out = words.filter((w) => w.nowhere || this.fates.get(wordsKey(w)) === "refused");
    return words.every((w) => out.includes(w) || this.fates.get(wordsKey(w)) === "kept") && out.length < words.length ? [...new Set(out.map((w) => w.path))] : [];
  }

  /**
   * Puts what someone else's lease keeps from being saved in the history, once. What didn't arrive goes with the next read.
   * `closing`: the page goes away, so what is on its way in an ordinary request, which ends with the page, goes again.
   */
  async keep(closing = false): Promise<void> {
    clearTimeout(this.keepTimer);
    if (!this.takenOver && this.claimed.size === 0) return;
    const words = this.heldWords();
    const as = JSON.stringify(words);
    const left = words.filter((w) => !w.nowhere && !this.fates.has(wordsKey(w)));
    if (left.length === 0 || (this.onItsWay?.as === as && (!closing || this.onItsWay.outlives))) return;
    const outlives = closing || this.leaving;
    const way = { as, outlives };
    this.onItsWay = way;
    const put = async (version: readonly Words[]): Promise<void> => {
      try {
        await this.checkpoint({ set: Object.fromEntries(version.map((w) => [w.path, w.value])), ...(this.takenNote ? { note: this.takenNote } : {}) }, outlives);
        for (const w of version) this.fates.set(wordsKey(w), "kept");
      } catch (error) {
        // It stays on the screen, which says that it is nowhere else.
        if (isTransient(error)) return;
        if (version.length === 1) this.fates.set(wordsKey(version[0]!), "refused");
        // One value the core refuses keeps none of the others out.
        else for (const w of version) if (!this.fates.has(wordsKey(w))) await put([w]);
      }
    };
    const versions = left.filter((w) => !w.whole).map((w) => [w]);
    if (left.some((w) => w.whole)) versions.push(words.filter((w) => w.whole && !w.nowhere && this.fates.get(wordsKey(w)) !== "refused"));
    // As the page goes away there is no time for one after the other.
    if (outlives) await Promise.all(versions.map(put));
    else for (const version of versions) await put(version);
    if (this.onItsWay === way) this.onItsWay = null;
    this.changed(null);
  }

  private keepSoon(): void {
    clearTimeout(this.keepTimer);
    if (this.disposed) return;
    if (this.goesOn === null) void this.keep();
    else this.keepTimer = setTimeout(() => void this.keep(), KEEP_DELAY_MS);
  }

  /**
   * The page goes away for good with words that no answer came for: they go into the history too, as nobody is here to see
   * the write refused should someone else have taken over just now.
   */
  lastWords(): void {
    if (this.takenOver) {
      void this.keep(true);
      return;
    }
    if (this.claimed.size > 0) void this.keep(true);
    const words = this.dirty || this.heldAt().some((h) => h.refusal.reason === LEASED) ? this.words().filter((w) => !w.nowhere && !this.isClaimed(w.path)) : [];
    const whole = words.filter((w) => w.whole);
    for (const version of [...words.filter((w) => !w.whole).map((w) => [w]), ...(whole.length > 0 ? [whole] : [])])
      void this.checkpoint({ set: Object.fromEntries(version.map((w) => [w.path, w.value])) }, true).catch(() => undefined);
  }

  /** Puts in the history what a choice leaves out and the core doesn't keep by itself. */
  private async keepLost(c: FieldConflict, choice: Choice): Promise<void> {
    // An item taken out holds no text of yours, and what is gone from the draft has no place in a version of it.
    const lost: JsonValue[] = [];
    if (!c.op && !c.gone) {
      if ((choice === "theirs" || choice === "typed") && !c.unset) lost.push(sidesOf(c)?.pick("mine") ?? c.mine);
      if (choice !== "typed" && c.typed && !c.typed.unset) lost.push(c.typed.value);
    }
    // (Not twice, where the one after it couldn't be kept.)
    let kept = this.kept.get(c.path) ?? [];
    for (const value of lost) if (!isEmpty(value) && !same(value, c.theirs) && !kept.some((k) => same(k, value))) {
      await this.checkpoint({ set: { [c.path]: value }, ...(this.lostNote ? { note: this.lostNote } : {}) });
      this.kept.set(c.path, (kept = [...kept, value]));
    }
    if (choice !== "mine" && choice !== "typed") return;
    // Theirs, in its writer's name: the core knows who that is. It does so by itself too as a draft is written over, but not
    // for the person's own from another window.
    try {
      await this.checkpoint({ asWritten: true });
    } catch (error) {
      // No draft: theirs was published, and is in the history.
      if (!(isAroniaError(error) && error.code === "not_found" && error.reason === "draft")) throw error;
    }
  }

  /** Keeps both after a conflict in a text: what is saved, then yours. */
  keepBoth(path: string): void {
    if (this.locked(path)) return;
    this.own(() => this.buffer.keepBoth(path));
    this.decided.add(path);
    this.changedBy.delete(path);
    this.elsewhere.delete(path);
    if (this.buffer.pending.length > 0) this.schedule();
    this.changed(path);
  }

  /** Keeps yours after a conflict: set again (or removed again) on the draft as it is now. */
  keepMine(path: string): void {
    if (this.locked(path)) return;
    this.own(() => this.buffer.keepMine(path));
    this.decided.add(path);
    this.changedBy.delete(path);
    this.elsewhere.delete(path);
    if (this.buffer.pending.length > 0) this.schedule();
    this.changed(path);
  }

  /** Keeps what was typed in the field since the conflict came, in place of both. */
  keepTyped(path: string): void {
    if (this.locked(path)) return;
    this.own(() => this.buffer.keepTyped(path));
    this.decided.add(path);
    this.changedBy.delete(path);
    this.elsewhere.delete(path);
    if (this.buffer.pending.length > 0) this.schedule();
    this.changed(path);
  }

  /** Takes theirs after a conflict: your value goes, the form shows what is saved. */
  takeTheirs(path: string): void {
    this.own(() => this.buffer.takeTheirs(path));
    this.decided.add(path);
    this.changedBy.delete(path);
    this.elsewhere.delete(path);
    if (this.buffer.pending.length > 0) this.schedule();
    else this.updateState();
    this.changed(path);
  }

  /** Sends refused changes again (at or inside a path, or all). */
  retryHeld(path?: string): void {
    if (this.readOnly) return;
    if (this.claimed.size === 0 && this.returning.size === 0) this.buffer.releaseHeld(path);
    else {
      const free = new Set(this.heldAt().flatMap((h) => (this.waits(pathOf(h.change)) ? [] : [topOf(pathOf(h.change))])));
      for (const top of free) if (path === undefined || isWithin(path, top)) this.buffer.releaseHeld(path ?? top);
    }
    this.schedule();
    this.changed(null);
  }

  /** Drops refused changes (at or inside a path, or all): the form shows what is saved there. */
  discardHeld(path?: string): void {
    this.own(() => this.buffer.discardHeld(path));
    this.updateState();
    this.changed(path);
  }

  /**
   * An edit in place opened on the page, which showed `seen` there. A page that still shows an earlier state of the
   * draft, or a place with a conflict, makes what is typed a conflict from the start.
   */
  openPlace(path: string, seen: string): void {
    const start = getAt(this.buffer.server, path, this.buffer.shape);
    const before = this.buffer.conflicts.get(path);
    const shown = asShown(seen);
    const stale = shown !== asShown(start) && shown !== asShown(this.valueAt(path)) && this.earlier.some((fields) => asShown(getAt(fields, path, this.buffer.shape)) === shown);
    this.place = { path, seen, start, origin: this.valueAt(path), moved: before !== undefined || stale, before, closed: false };
  }

  /** Whether someone else changed the place being edited on the page since the person saw it. */
  get placeMoved(): boolean {
    return this.place !== null && !this.place.closed && this.place.moved;
  }

  /** The place being edited on the page now. */
  get placeOpen(): string | null {
    return this.place !== null && !this.place.closed ? this.place.path : null;
  }

  /** What the place being edited on the page goes back to when the edit is cancelled. */
  get placeOrigin(): JsonValue | undefined {
    return this.place?.origin;
  }

  /** What was typed on the page over another person's change there: a conflict (yours the latest typed), not a write. */
  collide(value: JsonValue): void {
    if (this.place === null || !this.mayType(this.place.path)) return;
    const { path } = this.place;
    const conflict = this.buffer.collide(path, value);
    if (!this.changedBy.has(path)) this.noteConflicts([conflict]);
    this.updateState();
    this.changed(path);
  }

  /** The edit on the page was cancelled over another person's change: what it typed goes, an earlier conflict comes back. */
  uncollide(): void {
    if (this.place === null) return;
    const { path, before } = this.place;
    if (before) this.buffer.conflicts.set(path, before);
    else this.takeTheirs(path);
    this.updateState();
    this.changed(path);
  }

  /** The edit on the page ended. What it typed may not be written yet, so the place still says what it was based on. */
  closePlace(): void {
    if (this.place?.moved || !this.dirty) this.place = null;
    else if (this.place) this.place.closed = true;
  }

  /**
   * Takes a newer state of the draft while a place may be open on the page: typing there is based on what the page
   * showed as the edit started when that is the state read now (the session was behind the page); a place someone else
   * changed otherwise is marked, so what is typed next doesn't go over theirs unseen. `own`: the answer to the batch.
   */
  private take(fields: JsonObject, own: boolean, update: () => FieldConflict[]): FieldConflict[] {
    const place = this.place;
    if (place === null || place.moved) return update();
    const { path } = place;
    const at = (f: JsonObject) => getAt(f, path, this.buffer.shape);
    const was = at(this.buffer.server);
    const read = at(fields);
    const sent = this.buffer.inflight?.changes.find((c) => c.kind !== "op" && c.path === path);
    // Our own batch may have written all of what the place is in (a component removed and chosen again, an item put in).
    const around = own && this.buffer.inflight?.changes.some((c) => (c.kind !== "op" || c.op.op === "insert") && isWithin(path, pathOf(c)));
    if (place.seen !== null && same(was, place.start) && !same(read, was) && asShown(read) === asShown(place.seen)) {
      this.buffer.basedOn(path, was, read);
      if (same(place.origin, was)) place.origin = read;
      place.start = read;
    }
    const conflicts = update();
    const now = at(this.buffer.server);
    if (conflicts.some((c) => isWithin(path, c.path))) place.moved = true;
    else if (!same(now, was) && !same(now, place.start)) {
      // (What is there now may be newer than the answer: read while the batch was out, after someone else wrote.)
      if ((around && same(now, read)) || (sent && sent.kind !== "op" && same(now, sent.value))) {
        place.start = now;
        place.seen = null;
      } else place.moved = true;
    }
    return conflicts;
  }

  /** `lost`: because someone else has the lease, with the field the person was writing in then. */
  setReadOnly(readOnly: boolean, lost: { at: string | null } | null = null): void {
    const taken = readOnly && lost !== null;
    if (this.readOnly === readOnly && this.takenOver === taken) return;
    this.readOnly = readOnly;
    this.takenOver = taken;
    this.yieldsUntil = 0;
    this.turn++;
    this.goesOn = !taken ? null : this.place !== null && !this.place.closed ? this.place.path : lost.at;
    this.changed(null);
    if (taken) for (const [key, fate] of this.fates) if (fate === "refused") this.fates.delete(key);
    if (taken) void this.flush().then(() => this.keepSoon());
  }

  /**
   * The fields someone else has claimed now. `at`: the field the person is writing in, which takes text until they leave it. Only
   * what is typed in a claimed field waits; the rest of the form saves as before. A field that comes back sends what waited there once
   * the draft is read, as someone else may have written in it.
   */
  setClaimed(fields: ReadonlyMap<string, Lease>, at: string | null = null): void {
    const before = this.claimed;
    const taken = [...fields.keys()].filter((top) => !before.has(top));
    const back = [...before.keys()].filter((top) => !fields.has(top));
    if (taken.length === 0 && back.length === 0) {
      if ([...fields].some(([top, lease]) => before.get(top) !== lease)) {
        this.claimed = fields;
        this.changed(null);
      }
      return;
    }
    this.claimed = fields;
    this.yieldsUntil = 0;
    this.turn++;
    for (const top of taken) {
      this.returning.delete(top);
      const writing = this.place !== null && !this.place.closed ? this.place.path : at;
      if (!this.takenOver && writing !== null && topOf(writing) === top) this.goesOn = writing;
    }
    if (!this.takenOver && this.goesOn !== null && !this.isClaimed(this.goesOn)) this.goesOn = null;
    for (const top of back) if (this.unsavedAt(top) || this.behind.has(top)) this.returning.add(top);
    this.changed(null);
    if (taken.length > 0) {
      for (const [key, fate] of this.fates) if (fate === "refused") this.fates.delete(key);
      void this.flush().then(() => this.keepSoon());
    }
    if (this.returning.size > 0) void this.reread();
  }

  /** Claimed fields where the draft holds something else than the form shows, since their words waited as it was read. */
  private readonly behind = new Set<string>();

  /**
   * The draft as read, but for the fields whose words wait: those stay as they were typed, on what they were typed over, and meet
   * what is saved once the field is the person's again. `sent`: the batch it answers, whose own fields it has as they were written.
   */
  private besideClaims(fields: JsonObject, sent: readonly Change[] = [], also: ReadonlySet<string> = NO_FIELDS): JsonObject {
    if (this.claimed.size === 0 && this.returning.size === 0 && also.size === 0) return fields;
    const own = new Set(sent.map((c) => topOf(pathOf(c))));
    let out = fields;
    for (const top of new Set([...this.claimed.keys(), ...this.returning, ...also])) {
      if (own.has(top) || !this.unsavedAt(top)) {
        this.behind.delete(top);
        continue;
      }
      const was = this.buffer.server[top];
      if (same(fields[top], was)) continue;
      this.behind.add(top);
      const { [top]: _, ...rest } = out;
      out = was === undefined ? rest : { ...rest, [top]: was };
    }
    return out;
  }

  /** The person left the field that still took text after someone else took over. */
  leaveField(): void {
    if (this.goesOn === null) return;
    this.goesOn = null;
    this.changed(null);
    void this.flush().then(() => this.keep());
  }

  private updateState(): void {
    // Still saving, unless what waited became a conflict meanwhile.
    if ((this.state === "saving" || this.state === "unsaved") && (this.buffer.dirty || this.running !== null)) return;
    this.state = this.buffer.held.length > 0 || this.buffer.conflicts.size > 0 ? "attention" : "saved";
  }

  private schedule(): void {
    if (this.disposed) return;
    const changing = new Set(this.buffer.pending.filter((c) => !this.waits(pathOf(c))).map((c) => topOf(pathOf(c))));
    if (changing.size > 0) this.onChanging?.(changing);
    // A batch that didn't arrive goes again with the next write (its idempotency key keeps it to one write).
    this.state = this.state === "unsaved" ? "unsaved" : this.buffer.pending.length > 0 && this.buffer.pending.every((c) => this.waits(pathOf(c))) ? "attention" : "saving";
    clearTimeout(this.timer);
    const now = Date.now();
    this.waitingSince ??= now;
    const latest = Math.max(this.waitingSince + FIRST_WAIT * this.delay, this.sentAt + LONGEST_WAIT * this.delay);
    this.timer = setTimeout(() => void this.flush(true), Math.max(0, this.yieldsUntil - now, Math.min(this.delay, latest - now)));
  }

  /**
   * Writes now whatever isn't written yet, and waits for it (and for anything typed meanwhile). `byItself`: the person may
   * still be typing, so what they type while it is on its way waits for the next time.
   */
  async flush(byItself = false): Promise<void> {
    clearTimeout(this.timer);
    this.waitingSince = null;
    while (this.running) await this.running;
    if (!this.buffer.dirty) {
      // What waited came to nothing (an item put in and taken out again): it is saved as it is.
      if (this.state === "saving") {
        this.updateState();
        this.changed(null);
      }
      return;
    }
    this.running = this.run(byItself).finally(() => {
      this.running = null;
    });
    await this.running;
  }

  /**
   * Writes now, as the page is hidden or going away: there may be no time for an answer before the write, so an earlier one
   * does. Where there is none, it is asked first. What the write meets there is handled as any refusal, or by the next read.
   */
  async flushLeaving(): Promise<void> {
    this.leaving = true;
    this.hurry?.();
    try {
      await this.flush();
      await this.keep();
    } finally {
      this.leaving = false;
    }
  }

  /** The answer to a question before a write, or yes as the page goes away where the last answer was (`before`). */
  private async unlessLeaving(before: boolean, ask: () => Promise<boolean>): Promise<boolean> {
    if (!before) return ask();
    if (this.leaving) return true;
    const gone = new Promise<boolean>((resolve) => {
      this.hurry = () => resolve(true);
    });
    try {
      return await Promise.race([ask(), gone]);
    } finally {
      this.hurry = null;
    }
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
    this.changed(null);
    this.running = this.run().finally(() => {
      this.running = null;
    });
    await this.running;
  }

  /** Whether the next write makes the variant: there is nothing of it yet, on the site or in a draft. */
  get missing(): boolean {
    return this.addsLocale && this.target.locale !== null && !(this.sys.locales ?? []).includes(this.target.locale);
  }

  private write(batch: Batch): Promise<AuthoringResult<"entries.update">> {
    const { entry, locale, changeset } = this.target;
    const layer = changeset ? { changeset } : { target: "shared" };
    const { idempotencyKey } = batch;
    this.sentAt = Date.now();
    const patch = toPatch(batch.changes);
    // An ordinary request is cancelled as its tab closes.
    const options = { idempotencyKey, ...(this.leaving ? { keepalive: true } : {}) };
    const restored = [...this.restores.values()].find((r) => batch.changes.some((c) => putsBack(c, r)));
    const restoring = restored === undefined ? {} : {
      restoreTexts: restored.restoreTexts ?? {},
      ...(restored.undoneRevision === null ? {} : { undoneRevision: restored.undoneRevision }),
    };
    return this.missing && locale !== null
      ? this.api.call("entries.addLocale", { entry, locale, ...layer, fields: patch.set ?? {} }, options)
      : this.api.call("entries.update", { entry, locale, ...layer, ...patch, ...restoring, baseRevision: batch.baseRevision }, options);
  }

  /** Holds the batch, or only these of its changes, as someone else has the lease or a claim on their fields. */
  private hold(named: ReadonlySet<number> = new Set()): void {
    this.buffer.refuse(named, () => ({ code: "refused", reason: LEASED, message: "" }));
  }

  /** The changes of a batch that wait, by their place in it. `others`: fields a read just now said that someone else has. */
  private waitingIn(changes: readonly Change[], others: ReadonlySet<string> = NO_FIELDS): Set<number> {
    return new Set(changes.flatMap((c, i) => (this.waits(pathOf(c)) || others.has(topOf(pathOf(c))) ? [i] : [])));
  }

  /** Whether all that is held for the lease was saved after all, by a write whose answer never came: then nothing waits. */
  private landed(now: Entry): boolean {
    if (this.dirty || this.buffer.conflicts.size > 0 || this.buffer.held.length === 0 || !this.buffer.isIn(this.buffer.held.map((h) => h.change), fieldsOf(now.fields))) return false;
    this.buffer.discardHeld();
    return true;
  }

  private async run(byItself = false): Promise<void> {
    let theirs = false;
    let last = false;
    let wrote = false;
    const carried = new Set<string>();
    for (let rounds = 0; rounds < 8; rounds++) {
      // (Only autosave waits, for the answer to a claim and for whoever took over: leaving a field or the page always sends.)
      const claiming = byItself && !this.leaving ? this.claiming?.() : undefined;
      if (claiming) await Promise.race([claiming, new Promise((resolve) => setTimeout(resolve, this.delay))]);
      if (byItself && !this.takenOver && !this.leaving && Date.now() < this.yieldsUntil) break;
      const again = this.buffer.retry();
      const batch = again ?? this.buffer.take();
      if (batch === null) break;
      // Nothing answered: someone may have taken over meanwhile, and the batch may have landed. The draft says both.
      let now: Entry | null = null;
      let others: ReadonlySet<string> = NO_FIELDS;
      if (again !== null && (this.othersHold !== null || this.othersClaim !== null || this.waitingIn(batch.changes).size > 0)) {
        const { turn } = this;
        try {
          now = await this.read();
          // The lease went or came back since the question: the answer is about before that.
          if (turn !== this.turn) continue;
          theirs = this.othersHold?.(now.sys) === true;
          others = this.othersClaim?.(now.sys) ?? NO_FIELDS;
        } catch (error) {
          if (!this.takenOver && isTransient(error)) {
            this.failed(error);
            return;
          }
        }
      }
      const waiting = this.waitingIn(batch.changes, others);
      if (this.takenOver || theirs || waiting.size > 0) {
        const read = now;
        const fields = fieldsOf(read?.fields);
        if (read !== null && this.buffer.isIn(batch.changes, fields)) {
          // It landed: what was typed since goes on from it.
          const conflicts = this.take(fields, true, () => this.buffer.succeeded(fields, read.sys.revision));
          this.ownAnswered(batch.changes, fields);
          this.noteConflicts(conflicts);
          this.markers = readMarkers(read.sys.conflicts);
        } else if (waiting.size > 0 && read !== null && !this.takenOver && !theirs) {
          // What of the batch still applies is rebased on the draft as read, and the changes in someone else's fields are held instead of sent.
          // Claimed fields keep what this form showed there, not the other holder's saved value.
          const claimedFields = new Set(batch.changes.filter((_, index) => waiting.has(index)).map((c) => topOf(pathOf(c))));
          const readFields = this.besideClaims(fieldsOf(read.fields), [], claimedFields);
          const conflicts = this.buffer.conflicted(readFields, read.sys.revision, (change) => claimedFields.has(topOf(pathOf(change))));
          this.noteConflicts(conflicts);
        } else this.hold(this.takenOver || theirs ? undefined : waiting);
        if (read !== null) this.sys = read.sys;
        rounds--;
        continue;
      }
      const more = this.buffer.pending.length > 0;
      this.state = "saving";
      this.changed(null);
      const { changeset } = this.target;
      // Written where nothing of the entry is left, it would be in two places.
      let here = true;
      try {
        // (Nothing to ask of a published one: it goes out at once, as the tab may be closing.)
        const known = this.known?.target === this.target ? this.known : null;
        if (neverPublished(this) && (known === null || Date.now() - known.at > HERE_MS)) here = await this.unlessLeaving(known !== null, () => this.isHere(this));
      } catch (error) {
        this.failed(error);
        return;
      }
      if (!here) {
        this.buffer.refuse(new Set(), () => ({ code: "conflict", reason: ELSEWHERE, message: "" }));
        continue;
      }
      if (changeset !== null && this.takes !== undefined && this.taken !== changeset) {
        let takes: boolean;
        try {
          const { takes: ask } = this;
          takes = await this.unlessLeaving(this.admits === changeset, async () => {
            const answer = await ask(changeset, this.target.entry);
            this.admits = answer ? changeset : null;
            return answer;
          });
        } catch (error) {
          this.unread = true;
          this.failed(error);
          return;
        }
        this.unread = false;
        if (!takes) {
          this.buffer.refuse(new Set(), () => ({ code: "conflict", reason: "changesetSent", message: "" }));
          continue;
        }
      }
      // (Taken over while the questions above were asked.)
      const since = this.waitingIn(batch.changes);
      if (since.size > 0) {
        this.hold(this.takenOver ? undefined : since);
        continue;
      }
      try {
        const result = await this.write(batch);
        this.taken = changeset;
        wrote = true;
        this.noteWriteResult(batch, result);
        for (const other of otherLocalesOf(result)) carried.add(other);
        const answer = this.besideClaims(fieldsOf(result.entry.fields), batch.changes);
        const conflicts = this.take(answer, true, () => this.buffer.succeeded(answer, result.entry.sys.revision));
        this.ownAnswered(batch.changes, answer);
        this.noteConflicts(conflicts);
        this.sys = result.entry.sys;
        this.markers = readMarkers(result.draft?.conflicts);
        const visible = this.visibleWarnings(batch, result.warnings);
        this.warnings = visible;
        this.placedWarnings = visible.flatMap((warning) => {
          const path = warning.path ? this.locate?.(warning.path, answer) : null;
          return path ? [{ path, warning }] : [];
        });
        this.savedAt = result.entry.sys.updatedAt;
        // More than one batch takes: the ones that follow aren't new rounds.
        if (more) rounds--;
        else if (this.leaving) continue;
        else {
          // Someone else may have taken over, and wait for the last words: what was typed meanwhile goes too.
          const warned = result.warnings.some((w) => w.code === "leasedBy");
          if (warned) void this.yieldIfTaken();
          if (byItself && (last || !warned || this.buffer.pending.length === 0)) break;
          last = warned;
        }
      } catch (error) {
        // (Someone else made the variant first: theirs is read, and written to.)
        if (isConflict(error) && (await this.takenOut())) {
          // Written there, the entry would be in the changeset again, which someone took it out of.
          this.buffer.refuse(new Set(), () => ({ code: "conflict", reason: "takenOut", message: error instanceof Error ? error.message : String(error) }));
          continue;
        }
        if (isConflict(error) || (this.missing && isAroniaError(error) && error.reason === "variantExists")) {
          if (!(await this.settle())) return;
          continue;
        }
        if (isTransient(error)) {
          this.failed(error);
          return;
        }
        // Refused. Over a draft that moved since the batch's revision the refusal may be about a stale view (an item
        // someone else removed): read it again and rebase, as for a conflict. Otherwise what it names is held.
        let now: Entry | null = null;
        try {
          now = await this.readHere();
          if (now === null) continue;
        } catch (readError) {
          if (isTransient(readError)) {
            this.failed(readError);
            return;
          }
        }
        if (now !== null && now.sys.revision > batch.baseRevision) {
          this.sys = now.sys;
          this.noteConflicts(this.rebasedOn(now));
          continue;
        }
        // Someone else's claim refuses only what is in their field: the rest goes again.
        const theirFields = now !== null && isAroniaError(error) && error.reason === LEASED && this.othersHold?.(now.sys) !== true ? this.waitingIn(batch.changes, this.othersClaim?.(now.sys)) : NO_CHANGES;
        if (now !== null && theirFields.size > 0) {
          this.refusesOthers = true;
          this.sys = now.sys;
          this.hold(theirFields);
        } else this.refused(error, batch.changes);
      }
    }
    this.state = this.buffer.dirty ? (this.buffer.inflight ? "unsaved" : "saving") : "saved";
    if (this.state === "saved") this.updateState();
    if (this.buffer.pending.length > 0 && !this.disposed) this.schedule();
    if (this.takenOver || this.claimed.size > 0) this.keepSoon();
    this.changed();
    if (wrote) this.onWritten?.([...carried]);
  }

  /**
   * A write met someone's lease. That is also said of a field all languages share, when a colleague has another language open:
   * only the draft as read says whether this form's own lease went. Then the form says that nothing more comes, once what is on its
   * way has arrived. The saving never waits for this question.
   */
  private async yieldIfTaken(): Promise<void> {
    if (this.yielding) return;
    this.yielding = true;
    const { turn, target } = this;
    try {
      const { sys } = await this.read();
      if (this.disposed || target !== this.target) return;
      if (!this.takenOver) {
        if (turn !== this.turn || !(this.othersHold?.(sys) || [...(this.othersClaim?.(sys) ?? [])].some((top) => !this.isClaimed(top)))) return;
        // The form hears whose it is from the same read.
        this.sys = sys;
        this.changed(null);
        // (What was typed since the first answer is on its way by now: `run`.)
        while (this.running) await this.running;
        if (this.disposed || (this.state === "unsaved" && !this.takenOver)) return;
      }
      this.wroteLast();
    } catch {
      // Without an answer nothing is said, and whoever took over stops waiting by themselves.
    } finally {
      this.yielding = false;
    }
  }

  /**
   * Tells whoever took over that nothing more comes: the draft is kept in the history as this form wrote it, as their first
   * write would do. `useLeased` looks for that.
   */
  private wroteLast(): void {
    this.yieldsUntil = Date.now() + LONGEST_WAIT * this.delay;
    void this.checkpoint({ asWritten: true }).catch(() => undefined);
  }

  /** Why the last write isn't saved, while the state is `unsaved`: nothing answered (not that the host failed). */
  offline = false;
  /** Whether the last failed write may have landed: nothing answered, or a proxy did for the host. */
  private unsure = false;

  private failed(error: unknown): void {
    this.offline = !isAroniaError(error) || error.status === 0;
    this.unsure = this.offline || (isAroniaError(error) && error.status !== 429 && error.status !== 500 && error.status !== 503);
    this.buffer.failed();
    this.state = "unsaved";
    this.changed(null);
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
    if (reason === LEASED) this.refusesOthers = true;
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
      const matching = changes.flatMap((c, i) => {
        const at = pathOf(c);
        return index === i || (path !== null && (isWithin(path, at) || isWithin(at, path) || (c.kind === "op" && c.op.path === path))) ? [i] : [];
      });
      // A value refused in an item isn't about where the item was moved to: with the change that wrote it held, the move
      // goes on.
      const moveOnly = (i: number) => {
        const c = changes[i]!;
        return path !== null && c.kind === "op" && c.op.op === "move" && isInside(path, pathOf(c));
      };
      const wrote = matching.filter((i) => !moveOnly(i));
      for (const i of wrote.length > 0 ? wrote : matching) if (!named.has(i)) named.set(i, problem.message);
    }
    this.buffer.refuse(new Set(named.keys()), (_, i): Refusal => ({ code, reason, message: named.get(i) ?? detail }));
    this.changed(null);
  }

  /** Whether the open entry is in the changeset by what was written here, whatever an earlier read of it says. */
  get joined(): boolean {
    return this.target.changeset !== null && this.taken === this.target.changeset;
  }

  /** Whether the entry (or the language written here) was taken out of the changeset, by its latest event there. */
  private async takenOut(): Promise<boolean> {
    const { entry, locale, changeset } = this.target;
    if (changeset === null) return false;
    try {
      const events = await this.api.call("entries.events", { entry, limit: 25 });
      for (const { type, changeset: at, payload } of events.items) {
        if (at !== changeset) continue;
        if (type === "entry.draftSaved" || type === "changeset.entryAdded") return false;
        const parts = payload["parts"];
        if (type === "changeset.entryRemoved" && Array.isArray(parts) && parts.includes(locale)) return true;
      }
    } catch {
      // Without the events it is a conflict like any other.
    }
    return false;
  }

  /**
   * Goes on in another layer, with what isn't saved made on the draft there: it is sent, or waits for the ordinary choice
   * where that draft holds something else. The form stays open, so what the person is typing goes on.
   */
  async moveTo(changeset: string | null, now: Entry): Promise<void> {
    while (this.running) await this.running;
    this.target = { ...this.target, changeset };
    // (It was read there, or found there, right before.)
    this.known = { target: this.target, at: 0 };
    this.admits = changeset;
    this.unread = false;
    this.foundIn = null;
    this.sys = now.sys;
    this.markers = readMarkers(now.sys.conflicts);
    this.warnings = [];
    this.placedWarnings = [];
    this.earlier = [];
    this.kept.clear();
    this.changedBy.clear();
    this.takeUp(this.buffer.unsavedChanges(), now);
  }

  /** Makes these changes on the draft as read (text kept in the browser, or another layer's), and sends what applies. */
  takeUp(changes: readonly KeptChange[], now: Entry): void {
    const fields = fieldsOf(now.fields);
    const conflicts = this.take(fields, false, () => this.buffer.takeUp(changes, fields, now.sys.revision));
    this.elsewhere.clear();
    for (const c of conflicts) this.elsewhere.add(c.path);
    this.noteConflicts(conflicts);
    this.state = "saved";
    if (this.buffer.pending.length > 0) this.schedule();
    else this.updateState();
    this.changed();
  }

  /** Reads the draft again after a conflict; what still applies goes again, the rest is shown on its field. */
  private async settle(): Promise<boolean> {
    let now: Entry | null;
    try {
      now = await this.readHere();
    } catch (error) {
      this.failed(error);
      return false;
    }
    // (The next round holds what is typed.)
    if (now === null) return true;
    this.noteConflicts(this.rebasedOn(now));
    this.sys = now.sys;
    return true;
  }

  private rebasedOn(now: Entry): FieldConflict[] {
    const fields = this.besideClaims(fieldsOf(now.fields));
    return this.take(fields, false, () => this.buffer.conflicted(fields, now.sys.revision));
  }

  private noteConflicts(conflicts: readonly FieldConflict[]): void {
    this.followOthers();
    // Where a change met someone else's, what there is without the person's is theirs, without what the person saved
    // there before: the draft holds that too (a fact taken out of a component they then replaced).
    for (const c of conflicts) {
      const top = topOf(c.path);
      const f = this.undoing?.fields.get(top);
      if (!f || c.gone || c.theirs === undefined) continue;
      const theirs = getAt({ [top]: f.others ?? null }, c.path, this.buffer.shape) ?? c.theirs;
      f.was = setAt({ [top]: f.was ?? null }, c.path, theirs, this.buffer.shape)[top];
    }
    if (conflicts.length === 0) return;
    this.changed(null);
    const changed = conflicts.filter((c) => !this.elsewhere.has(c.path));
    if (changed.length === 0) return;
    void this.whoChanged(changed.map((c) => topOf(c.path))).then((by) => {
      let any = false;
      for (const c of changed) {
        const name = by.get(topOf(c.path));
        if (name && this.buffer.conflicts.has(c.path)) {
          this.changedBy.set(c.path, { actor: name, theirs: c.theirs });
          any = true;
        }
      }
      if (any) this.changed(null);
    });
  }

  private read(): Promise<Entry> {
    return this.api.call("entries.get", { entry: this.target.entry, locale: this.target.locale, changeset: this.target.changeset });
  }

  /**
   * Whether the form's layer has the entry, by what was read of it there. Where another has it, the form is told to go there
   * and nothing is taken from here: an empty stand-in is no draft, neither to show nor to write in.
   */
  private async isHere(read: Pick<Entry, "sys">): Promise<boolean> {
    const { target } = this;
    const at = await whereIs(this.api, target, read);
    // The form went on elsewhere meanwhile: what was asked is about a layer it left.
    if (this.target !== target) return false;
    const here = sameId(at, target.changeset);
    this.known = here ? { target, at: Date.now() } : null;
    if (here && this.foundIn === null) return true;
    this.foundIn = here ? null : { changeset: at };
    this.changed(null);
    return here;
  }

  /** The draft as it is now, or null where the form's layer has nothing of the entry. */
  private async readHere(): Promise<Entry | null> {
    const now = await this.read();
    return (await this.isHere(now)) ? now : null;
  }

  /**
   * Who last saved each of these fields in this layer and language, from the entry's events (newest first). Nobody where
   * something else has changed the field since: a publish from another layer, the draft moved to one, or the draft discarded.
   */
  private async whoChanged(fields: readonly string[]): Promise<Map<string, ActorLike | null>> {
    const out = new Map<string, ActorLike | null>();
    const { revision } = this.buffer;
    try {
      const { entry, locale, changeset } = this.target;
      let cursor: string | null = null;
      for (let page = 0; page < EVENT_PAGES; page++) {
        const events: AuthoringResult<"entries.events"> = await this.api.call("entries.events", { entry, limit: 100, ...(cursor === null ? {} : { cursor }) });
        for (const event of events.items) {
          const { payload, type } = event;
          const here = (event.changeset ?? null) === changeset;
          const changes = (part: JsonValue | undefined, names: string) => {
            const at = isObject(part) ? (part["locale"] ?? null) : null;
            const list = isObject(part) && (at === null || at === locale) ? part[names] : null;
            return Array.isArray(list) ? fields.filter((field) => !out.has(field) && list.includes(field)) : [];
          };
          if (type === "entry.published" && !here && Array.isArray(payload["parts"])) for (const field of payload["parts"].flatMap((part) => changes(part, "changedFields"))) out.set(field, null);
          if (type === "entry.draftDiscarded" && here) for (const field of changes(payload, "changedFields")) out.set(field, null);
          if (type === "entry.draftRebased" && here) for (const field of changes(payload, "viewChanged")) out.set(field, null);
          // (Saved after the text that is shown: not its writer.)
          if (type === "entry.draftSaved" && here && !(Number(payload["revision"]) > revision)) for (const field of changes(payload, "fields")) out.set(field, event.actor);
        }
        cursor = events.next;
        if (cursor === null || fields.every((field) => out.has(field))) break;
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
    // Words that wait for the lease stay in their field as they were typed. They meet what is saved once it is the person's again.
    if (this.takenOver && this.unsaved && !this.landed(entry)) {
      this.changed(null);
      return;
    }
    if (entry.sys.conflicts !== undefined) this.markers = readMarkers(entry.sys.conflicts);
    // While a batch is on its way and a field is claimed or coming back, this read may be older than the form's words
    // there: the batch's answer, or the next read after it, brings them in. Don't keep it as the newer state meanwhile.
    if (this.buffer.inflight !== null && (this.claimed.size > 0 || this.returning.size > 0)) {
      this.changed(null);
      return;
    }
    const before = this.buffer.server;
    // With nothing on its way the fields the person has again take what is saved, and what waited there goes.
    const back = this.buffer.inflight === null ? [...this.returning] : [];
    for (const top of back) this.returning.delete(top);
    const again = back.some((top) => this.behind.delete(top));
    const fields = this.besideClaims(fieldsOf(entry.fields));
    this.noteConflicts(this.take(fields, false, () => this.buffer.refresh(fields, entry.sys.revision, again)));
    const sendable = back.filter((top) => this.heldAt().some((h) => h.refusal.reason === LEASED && isWithin(pathOf(h.change), top)));
    for (const top of sendable) this.buffer.releaseHeld(top);
    if (sendable.length > 0 && this.buffer.pending.length > 0) this.schedule();
    if (this.buffer.server !== before) this.earlier = [...this.earlier, before].slice(-KEPT_STATES);
    this.updateState();
    this.changed();
  }

  /** Reads the draft again now (as `refreshed`); one that can't be read is left to the next time. */
  async reread(): Promise<void> {
    void this.keep();
    try {
      const now = await this.readHere();
      if (now !== null) this.refreshed(now);
    } catch {
      // Read again later.
    }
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
    let written = false;
    let result: T | undefined;
    try {
      result = await write(this.buffer.revision);
      written = true;
      try {
        const now = await this.readHere();
        if (now !== null) this.refreshed(now);
      } catch {
        // Not read now: the next refresh brings it (and an answer older than the form's is ignored).
      }
      return result;
    } finally {
      this.running = null;
      release();
      if (this.buffer.pending.length > 0 && !this.disposed) this.schedule();
      this.changed();
      if (written) this.onWritten?.(otherLocalesOf(result));
    }
  }

  /**
   * Undoes a write from elsewhere (a version brought back): each top field goes from what that write left to what it held
   * before, and what anyone changed in it since stays. Returns what changed in the form.
   */
  takeBack(fields: ReadonlyMap<string, { before: JsonValue | undefined; after: JsonValue | undefined }>): Write[] {
    if (this.readOnly || [...fields.keys()].some((top) => this.isClaimed(top))) return [];
    const { shape } = this.buffer;
    const writes = [...fields].flatMap(([top, { before, after }]) => writesTo(shape, top, this.values[top], merge(shape, top, after, before, this.values[top], "theirs")));
    for (const w of writes) {
      if (w.kind === "set") this.set(w.path, w.value, w.unset);
      else this.op(w.op);
    }
    return writes;
  }

  /** The person discarded what isn't saved: it goes, and nothing more is sent. */
  abandon(): void {
    this.buffer.clear();
    this.changedBy.clear();
    this.state = "saved";
    this.dispose();
    this.changed();
  }

  dispose(): void {
    this.disposed = true;
    clearTimeout(this.timer);
    clearTimeout(this.keepTimer);
  }
}

