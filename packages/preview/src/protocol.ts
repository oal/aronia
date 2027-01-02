// The preview protocol (docs/spec/07-frontend.md#the-admin-preview-pane): its version, features and limits, every message
// between the admin and the page it frames, and the readers both sides check what they receive with. The admin imports this
// module alone (`@aronia-cms/preview/protocol`), so it imports nothing and touches no DOM. A deployed site's package and the
// host's admin can be of different versions: a message of another version reads as null, and a new ability is a new name in
// `features`, never a new version.

/**
 * The preview protocol's version, on every message between the overlay and the admin (docs/spec/07-frontend.md#visual-editing):
 * 2 since M17 (docs/spec/07-frontend.md#editing-on-the-page). A message with another version is ignored.
 */
export const PREVIEW_PROTOCOL_VERSION = 2;

/**
 * What this overlay does beyond focus and highlight, said in `aronia:ready`: reads stega marks, applies `aronia:patch`,
 * edits plain text in place (`aronia:fields`, `aronia:edit`), points (`aronia:point`, M22-A), asks for fields to be
 * opened over the page (`open` in `aronia:fields`, `aronia:opened`, `aronia:region`, M23), compares two frames
 * (`aronia:outline`, `aronia:scroll`, `aronia:scrollTo`, M24), leaves the page to itself (`aronia:browse`), and says while it
 * does which text was double-clicked (`aronia:offer`), and marks what is commented on and says what is selected
 * (`aronia:comments`, `aronia:selection`, `aronia:chosen`, `aronia:marks`).
 */
export const PREVIEW_FEATURES: readonly string[] = ["stega", "patch", "edit", "point", "open", "compare", "blocks", "browse", "offer", "comments"];

/**
 * What a static frame (a picture of the page, M24) says in its one `aronia:ready`: that it is static, and that it keeps its
 * slot state apart from the tab's other frames (`compare`), so the admin may load more pictures of the site at once.
 */
export const STATIC_FEATURES: readonly string[] = ["compare", "static"];

// ---- Limits ----

/** How many anchors a message carries at most (more are ignored). */
export const MAX_ANCHORS = 24;

/** How many changed blocks one outline entry (or a scroll-to) may name (more are ignored). */
export const MAX_BLOCKS = 64;

/** How long a fingerprint of a region's text is, at most. */
export const FINGERPRINT_LENGTH = 64;

/** How many comments the admin has marked on a page at most (more are ignored). */
export const MAX_COMMENT_MARKS = 500;

/** How many entries a page names as shown, at most. */
export const MAX_SHOWN_ENTRIES = 200;

/** How long the words a comment quotes are, at most. */
export const QUOTE_LENGTH = 500;

/** How much text on each side of the words goes with them, to tell equal ones apart. */
export const QUOTE_CONTEXT = 32;

const CHARACTERS = typeof Intl === "object" && typeof Intl.Segmenter === "function" ? new Intl.Segmenter(undefined, { granularity: "grapheme" }) : null;
/** How far around a cut is looked for the character it is in. */
const LONGEST_CHARACTER = 64;

/** The place at or before `at` (or with `after`, at or after it) where a character as people see them begins: an emoji is several code units. */
export function characterAt(text: string, at: number, after = false): number {
  if (at <= 0) return 0;
  if (at >= text.length) return text.length;
  const from = Math.max(0, at - LONGEST_CHARACTER);
  const found = CHARACTERS?.segment(text.slice(from, at + LONGEST_CHARACTER)).containing(at - from);
  if (found !== undefined && (from === 0 || found.index > 0)) {
    const begins = from + found.index;
    return begins === at || !after ? begins : begins + found.segment.length;
  }
  const splits = /[\uD800-\uDBFF]/.test(text[at - 1]!) && /[\uDC00-\uDFFF]/.test(text[at]!);
  return splits ? at + (after ? 1 : -1) : at;
}

/** The first `most` code units of a text, or the last with `fromEnd`, in whole characters. */
export function cutText(text: string, most: number, fromEnd = false): string {
  if (text.length <= most) return text;
  return fromEnd ? text.slice(characterAt(text, text.length - most, true)) : text.slice(0, characterAt(text, most));
}

// ---- Messages from the page to the admin (`aronia:point` goes both ways) ----

/** Where a region is, in the pixels of the page's own viewport. */
export interface RegionRect {
  x: number;
  y: number;
  width: number;
  height: number;
}

/** A place in a region's text. The numbers count characters of `text`. */
export interface CaretPlace {
  /** The text of the block that was clicked, as the page shows it. */
  text: string;
  /** How many blocks before it in the region have the same text. */
  nth: number;
  at: number;
  /** The word at the place (both are `at` where there is none). */
  from: number;
  to: number;
  /** A double-click: the word is selected. */
  select?: true;
}

/** Preview to admin: a region was clicked; the admin focuses the field. */
export interface FocusMessage {
  type: "aronia:focus";
  version: number;
  entry: string;
  locale: string;
  path: string;
  /** With `open` in `aronia:fields` (M23): where the region is. */
  rect?: RegionRect | null;
  /** With `open` in `aronia:fields` (M23): the person asked for the field (a double-click, Enter, Alt-click). */
  open?: true;
  /** Where in the region's text the person clicked, for the caret in the field. */
  caret?: CaretPlace;
}

/**
 * Preview to admin (M23): where the region of the open field is now (`rect`, null while the page doesn't show it), or,
 * with `ended`, that the person clicked the page outside every region (`away`) or pressed Escape there (`escape`).
 */
export interface RegionMessage {
  type: "aronia:region";
  version: number;
  entry: string;
  locale: string;
  path: string;
  rect: RegionRect | null;
  ended?: "away" | "escape";
}

/**
 * Preview to admin: while the person browses, text of a field was double-clicked (`offer`), so the admin may offer to edit
 * it; or, with null, what was offered goes (a scroll, another press, Escape). Sent only after `offer` in `aronia:browse`.
 */
export interface OfferMessage {
  type: "aronia:offer";
  version: number;
  offer: { entry: string; locale: string; path: string; rect: RegionRect | null; word: RegionRect; caret: CaretPlace } | null;
}

/** Preview to admin: the overlay is listening (after each load), on this page, and does these things (`features`). */
export interface ReadyMessage {
  type: "aronia:ready";
  version: number;
  path: string;
  features: string[];
}

/** Preview to admin: a region's text edited in place (`start`, each `input`, then `commit`, which carries the final value, or `cancel`). */
export interface EditMessage {
  type: "aronia:edit";
  version: number;
  entry: string;
  locale: string;
  path: string;
  value: string;
  phase: "start" | "input" | "commit" | "cancel";
}

/**
 * A place on the page, by a region: its address, which of the regions with that address it is in document order
 * (`occurrence`, from 0), a short fingerprint of its text (`text`; null for a region holding others, as a rich-text field's
 * whole region does), where the reference line is from its top (`offset`, signed CSS pixels: negative while the region is
 * below the line, more than its height once it is above), and its height (`height`, CSS pixels).
 */
export interface ScrollAnchor {
  entry: string;
  path: string;
  occurrence: number;
  text: string | null;
  offset: number;
  height: number;
}

/** Preview to admin (M24): where the page is after the person scrolled it: anchors, nearest first, and how far down it is (0 to 1). */
export interface ScrollMessage {
  type: "aronia:scroll";
  version: number;
  anchors: ScrollAnchor[];
  ratio: number;
}

/**
 * What a person may comment on (docs/spec/15-comments.md): the words selected, by the field they are of; a picture, by its
 * field and without a quote; or, with `entry` null, text whose address the page doesn't carry, which only the page as a
 * whole can be commented on for.
 */
export interface CommentSelection {
  entry: string | null;
  locale: string | null;
  path: string | null;
  quote: string | null;
  before: string;
  after: string;
  rect: RegionRect;
}

/**
 * Preview to admin: what is selected now, after the person's own act in the frame, and again as it moves; null when nothing is.
 * With `write` they asked to comment on it (the key, or a picture's own button), and a null selection is then the whole page.
 */
export interface SelectionMessage {
  type: "aronia:selection";
  version: number;
  selection: CommentSelection | null;
  write?: true;
}

/** Preview to admin: a comment's marked words (or with `marker` its marker) were pressed, or with null the page beside them, or Escape. */
export interface ChosenMessage {
  type: "aronia:chosen";
  version: number;
  id: string | null;
  marker?: true;
}

/**
 * Preview to admin: which of the comments the page shows, in its order, where the chosen one is (null while it doesn't show), and
 * the entries the page shows anything of, whose comments it can mark.
 */
export interface MarksMessage {
  type: "aronia:marks";
  version: number;
  found: string[];
  entries: string[];
  chosen: { id: string; rect: RegionRect } | null;
}

// ---- Messages from the admin to the page ----

/**
 * Admin to preview: outline the regions of a field (`path`), or of the whole entry (no `path`); `entry: null` clears
 * the outline.
 */
export interface HighlightMessage {
  type: "aronia:highlight";
  version: number;
  entry: string | null;
  path?: string;
}

/** A field the admin takes edits for from the page: its form path, label (in the admin's language), and lines. */
export interface EditableField {
  path: string;
  label: string;
  multiLine: boolean;
}

/**
 * What the overlay announces as an edit starts and ends, in the admin's language; `{label}` is the field's label. The
 * overlay has no catalogue of its own: without these it says it in plain English.
 */
export interface EditMessages {
  start?: string;
  startMultiLine?: string;
  commit?: string;
  cancel?: string;
  /** Beside a link that holds a field (M17-C3): how to reach the field, since a plain click follows the link. */
  linkHint?: string;
  /** Beside a link a tap just selected (`open: "tap"`): how to follow it. */
  followHint?: string;
}

/**
 * How the admin opens a region's field over the page: `double`, a double-click, Enter or
 * Alt-click on a region that isn't edited in place; `tap`, on a phone, where a tap selects the region (one inside a link
 * too) and the admin offers to edit it.
 */
export type OpenMode = "double" | "tap";

/** Admin to preview: the open form's entry, locale (null for an entry without variants) and the fields it takes from the page. */
export interface FieldsMessage {
  type: "aronia:fields";
  version: number;
  entry: string;
  locale: string | null;
  editable: EditableField[];
  messages?: EditMessages;
  /** Whether and how the admin opens fields over the page; left out where it doesn't (the editor's pane, an older admin). */
  open?: OpenMode;
}

/**
 * Admin to preview: a plain text field's value as the editor types (`previous`: the value the form showed before).
 * `locale` is null for an entry without variants, whose fields read the same in every locale the page shows.
 */
export interface PatchMessage {
  type: "aronia:patch";
  version: number;
  entry: string;
  locale: string | null;
  path: string;
  value: string;
  previous: string;
}

/**
 * Admin to preview (M22-A): outline regions under the pointer and send the next one clicked (or chosen with Enter) as
 * `aronia:focus`, without following a link or starting an edit (`on: true`), or stop (`on: false`). Preview to admin
 * with `on: false` when Escape ended it there.
 */
export interface PointMessage {
  type: "aronia:point";
  version: number;
  on: boolean;
}

/**
 * Admin to preview: the person browses (`on: true`), so no region is outlined under the pointer and a click on one is the
 * page's; or the regions answer again (`on: false`, as they do until the admin says otherwise). What the admin highlights
 * is outlined either way, and pointing works in both. With `offer` the page says which text is double-clicked meanwhile.
 */
export interface BrowseMessage {
  type: "aronia:browse";
  version: number;
  on: boolean;
  offer?: true;
}

/** Admin to preview (M23): the region whose field is open over the page (its place is sent as it moves), or null for none. */
export interface OpenedMessage {
  type: "aronia:opened";
  version: number;
  ref: { entry: string; locale: string; path: string } | null;
}

/** How an outline is drawn: the after side's solid, the before side's dashed. */
export type OutlineStyle = "solid" | "dashed";

/** A changed block (or table row) inside a field's region: the field's path, a fingerprint of its text, and which match of that text it is (M24). */
export interface OutlineBlock {
  path: string;
  text: string;
  occurrence: number;
}

/**
 * An entry to outline: its regions at those paths (the changed ones), or all of its regions without `paths`; where it
 * has changed blocks, those inside the field's region (with `current` the index of the one being reviewed); and a
 * changed field or component (`currentPath`, e.g. `body[k:q]`) whose own regions are the current one when it has no
 * block fingerprint.
 */
export interface OutlineEntry {
  entry: string;
  paths?: string[];
  blocks?: OutlineBlock[];
  current?: number;
  currentPath?: string;
}

/**
 * Admin to preview (M24): outline these entries' regions, in this style, with one label per entry (`labels`, by entry id;
 * an entry without one gets none). The set replaces the last; an empty `entries` clears it. It is the admin's opt-in too:
 * the page says where it is (`aronia:scroll`) only once one came.
 */
export interface OutlineMessage {
  type: "aronia:outline";
  version: number;
  entries: OutlineEntry[];
  style: OutlineStyle;
  labels: Record<string, string>;
}

/**
 * Admin to preview (M24): put the reference line where the other frame's is, by the anchors this page shares with it
 * (`lineTarget`), else at the ratio, at once. With `entry`, bring that entry's first outlined region (else its first region)
 * into view instead, and stay put when the page has none.
 */
export interface ScrollToMessage {
  type: "aronia:scrollTo";
  version: number;
  anchors: ScrollAnchor[];
  ratio: number;
  entry?: string;
  /** A field of `entry` to bring into view (else its first outlined region), M24. */
  path?: string;
  /** A changed block (or table row) to bring into view, by its text inside the field's region; falls back to the field's region. */
  block?: OutlineBlock;
}

/** `open`, `fixed` in a changeset, or the one being written (`draft`). */
export type CommentTone = "open" | "fixed" | "draft";

/** A comment to mark on the page, by its anchor: `path` null for a comment on the whole entry, `locale` null for every language. */
export interface CommentMark {
  id: string;
  entry: string;
  locale: string | null;
  path: string | null;
  quote?: string;
  before?: string;
  after?: string;
  tone: CommentTone;
  /** What its marker shows (who wrote it, how many wrote); no marker without it. */
  label?: string;
  /** What the marker is called for a person who doesn't see it. */
  name?: string;
}

/**
 * Admin to preview: the comments to mark, and the one whose thread is open. The set replaces the last. With `select` the page
 * says what is selected (`aronia:selection`): the person may comment. `messages` are in the admin's language.
 */
export interface CommentsMessage {
  type: "aronia:comments";
  version: number;
  marks: CommentMark[];
  chosen: string | null;
  select: boolean;
  /** How large the admin draws the page (0.5: half its size): a marker keeps its own size on the screen. 1 without it. */
  scale?: number;
  messages: { comment?: string; list?: string };
}

/** Every message the admin sends. */
export type AdminMessage = BrowseMessage | CommentsMessage | FieldsMessage | HighlightMessage | OpenedMessage | OutlineMessage | PatchMessage | PointMessage | ScrollToMessage;

// ---- Shared by several readers ----

const clamp = (n: number) => Math.min(1, Math.max(0, n));

function readAnchor(value: unknown): ScrollAnchor | null {
  if (typeof value !== "object" || value === null) return null;
  const { entry, path, occurrence, text, offset, height } = value as Partial<Record<keyof ScrollAnchor, unknown>>;
  if (typeof entry !== "string" || typeof path !== "string" || entry.length === 0 || path.length === 0) return null;
  if (typeof occurrence !== "number" || !Number.isInteger(occurrence) || occurrence < 0) return null;
  if (typeof offset !== "number" || !Number.isFinite(offset)) return null;
  if (height !== undefined && (typeof height !== "number" || !Number.isFinite(height) || height < 0)) return null;
  if (text !== null && text !== undefined && typeof text !== "string") return null;
  return { entry, path, occurrence, text: typeof text === "string" && text.length > 0 ? text.slice(0, FINGERPRINT_LENGTH) : null, offset, height: typeof height === "number" ? height : 0 };
}

function readPosition(m: { anchors?: unknown; ratio?: unknown }): ScrollPosition | null {
  if (!Array.isArray(m.anchors) || typeof m.ratio !== "number" || !Number.isFinite(m.ratio)) return null;
  const anchors = m.anchors.slice(0, MAX_ANCHORS).map(readAnchor);
  if (anchors.some((a) => a === null)) return null;
  return { anchors: anchors as ScrollAnchor[], ratio: clamp(m.ratio) };
}

function readBlock(value: unknown): OutlineBlock | null {
  if (typeof value !== "object" || value === null) return null;
  const { path, text, occurrence } = value as Partial<Record<keyof OutlineBlock, unknown>>;
  if (typeof path !== "string" || path.length === 0) return null;
  if (typeof text !== "string" || text.length === 0 || text.length > FINGERPRINT_LENGTH) return null;
  if (typeof occurrence !== "number" || !Number.isInteger(occurrence) || occurrence < 0) return null;
  return { path, text, occurrence };
}

function readRect(value: unknown): RegionRect | null {
  if (typeof value !== "object" || value === null) return null;
  const { x, y, width, height } = value as { [K in keyof RegionRect]?: unknown };
  const number = (n: unknown): n is number => typeof n === "number" && Number.isFinite(n);
  return number(x) && number(y) && number(width) && number(height) ? { x, y, width, height } : null;
}

// ---- What the admin's messages say, read by the page ----

/** Reads a highlight message: null for anything else, or another version of the protocol. */
export function readHighlight(data: unknown): HighlightMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as { type?: unknown; version?: unknown; entry?: unknown; path?: unknown };
  if (m.type !== "aronia:highlight" || m.version !== PREVIEW_PROTOCOL_VERSION) return null;
  if (m.entry !== null && typeof m.entry !== "string") return null;
  if (m.path !== undefined && typeof m.path !== "string") return null;
  return { type: "aronia:highlight", version: PREVIEW_PROTOCOL_VERSION, entry: m.entry, ...(typeof m.path === "string" ? { path: m.path } : {}) };
}

/** Reads a point message: null for anything else, or another version of the protocol. */
export function readPoint(data: unknown): PointMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as { type?: unknown; version?: unknown; on?: unknown };
  if (m.type !== "aronia:point" || m.version !== PREVIEW_PROTOCOL_VERSION || typeof m.on !== "boolean") return null;
  return { type: "aronia:point", version: PREVIEW_PROTOCOL_VERSION, on: m.on };
}

/** Reads a browse message: null for anything else, or another version of the protocol. */
export function readBrowse(data: unknown): BrowseMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as { type?: unknown; version?: unknown; on?: unknown; offer?: unknown };
  if (m.type !== "aronia:browse" || m.version !== PREVIEW_PROTOCOL_VERSION || typeof m.on !== "boolean") return null;
  return { type: "aronia:browse", version: PREVIEW_PROTOCOL_VERSION, on: m.on, ...(m.offer === true ? { offer: true as const } : {}) };
}

/** Reads an opened message: null for anything else, or another version of the protocol. */
export function readOpened(data: unknown): OpenedMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as { type?: unknown; version?: unknown; ref?: unknown };
  if (m.type !== "aronia:opened" || m.version !== PREVIEW_PROTOCOL_VERSION) return null;
  if (m.ref === null) return { type: "aronia:opened", version: PREVIEW_PROTOCOL_VERSION, ref: null };
  if (typeof m.ref !== "object") return null;
  const { entry, locale, path } = m.ref as { entry?: unknown; locale?: unknown; path?: unknown };
  if (typeof entry !== "string" || typeof locale !== "string" || typeof path !== "string" || entry.length === 0 || path.length === 0) return null;
  return { type: "aronia:opened", version: PREVIEW_PROTOCOL_VERSION, ref: { entry, locale, path } };
}

/** Reads a patch message: null for anything else, or another version of the protocol. */
export function readPatch(data: unknown): PatchMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as Partial<Record<keyof PatchMessage, unknown>>;
  if (m.type !== "aronia:patch" || m.version !== PREVIEW_PROTOCOL_VERSION) return null;
  const { entry, locale, path, value, previous } = m;
  if (typeof entry !== "string" || (locale !== null && typeof locale !== "string") || typeof path !== "string" || typeof value !== "string" || typeof previous !== "string") return null;
  if (entry.length === 0 || path.length === 0) return null;
  return { type: "aronia:patch", version: PREVIEW_PROTOCOL_VERSION, entry, locale, path, value, previous };
}

/** Reads a fields message of this protocol version: null for anything else. */
export function readFields(data: unknown, version: number = PREVIEW_PROTOCOL_VERSION): FieldsMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as { type?: unknown; version?: unknown; entry?: unknown; locale?: unknown; editable?: unknown; messages?: unknown; open?: unknown };
  if (m.type !== "aronia:fields" || m.version !== version) return null;
  if (typeof m.entry !== "string" || m.entry.length === 0 || (m.locale !== null && typeof m.locale !== "string") || !Array.isArray(m.editable)) return null;
  const editable: EditableField[] = [];
  for (const item of m.editable as unknown[]) {
    if (typeof item !== "object" || item === null) continue;
    const f = item as { path?: unknown; label?: unknown; multiLine?: unknown };
    if (typeof f.path === "string" && f.path.length > 0) editable.push({ path: f.path, label: typeof f.label === "string" ? f.label : f.path, multiLine: f.multiLine === true });
  }
  const messages: EditMessages = {};
  if (typeof m.messages === "object" && m.messages !== null) {
    for (const key of ["start", "startMultiLine", "commit", "cancel", "linkHint", "followHint"] as const) {
      const text = (m.messages as Record<string, unknown>)[key];
      if (typeof text === "string") messages[key] = text;
    }
  }
  return { type: "aronia:fields", version, entry: m.entry, locale: m.locale, editable, messages, ...(m.open === "double" || m.open === "tap" ? { open: m.open } : {}) };
}

/** Reads an outline message: null for anything else, or another version of the protocol. */
export function readOutline(data: unknown, version: number = PREVIEW_PROTOCOL_VERSION): OutlineMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as { type?: unknown; version?: unknown; entries?: unknown; style?: unknown; labels?: unknown };
  if (m.type !== "aronia:outline" || m.version !== version || !Array.isArray(m.entries)) return null;
  const entries: OutlineEntry[] = [];
  for (const item of m.entries) {
    if (typeof item !== "object" || item === null) return null;
    const { entry, paths, blocks: rawBlocks, current, currentPath } = item as { entry?: unknown; paths?: unknown; blocks?: unknown; current?: unknown; currentPath?: unknown };
    if (typeof entry !== "string" || entry.length === 0) return null;
    const entryOut: OutlineEntry = { entry };
    if (paths !== undefined) {
      if (!Array.isArray(paths) || !paths.every((p): p is string => typeof p === "string" && p.length > 0)) return null;
      entryOut.paths = paths;
    }
    if (rawBlocks !== undefined) {
      if (!Array.isArray(rawBlocks)) return null;
      const read = rawBlocks.slice(0, MAX_BLOCKS).map(readBlock);
      if (read.some((b) => b === null)) return null;
      entryOut.blocks = read as OutlineBlock[];
      if (current !== undefined) {
        if (typeof current !== "number" || !Number.isInteger(current) || current < 0) return null;
        if (current < entryOut.blocks.length) entryOut.current = current;
      }
    } else if (current !== undefined) return null;
    if (currentPath !== undefined) {
      if (typeof currentPath !== "string" || currentPath.length === 0) return null;
      entryOut.currentPath = currentPath;
    }
    entries.push(entryOut);
  }
  const labels: Record<string, string> = {};
  if (typeof m.labels === "object" && m.labels !== null) {
    for (const [entry, label] of Object.entries(m.labels)) if (typeof label === "string") labels[entry] = label;
  }
  return { type: "aronia:outline", version, entries, style: m.style === "dashed" ? "dashed" : "solid", labels };
}

/** Reads a scroll-to message (admin to preview): null for anything else, or another version of the protocol. */
export function readScrollTo(data: unknown, version: number = PREVIEW_PROTOCOL_VERSION): ScrollToMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as { type?: unknown; version?: unknown; anchors?: unknown; ratio?: unknown; entry?: unknown; path?: unknown; block?: unknown };
  if (m.type !== "aronia:scrollTo" || m.version !== version) return null;
  const position = readPosition(m);
  if (position === null) return null;
  const out: ScrollToMessage = { type: "aronia:scrollTo", version, ...position };
  if (typeof m.entry === "string" && m.entry.length > 0) out.entry = m.entry;
  if (m.path !== undefined) {
    if (typeof m.path !== "string" || m.path.length === 0) return null;
    out.path = m.path;
  }
  if (m.block !== undefined) {
    const block = readBlock(m.block);
    if (block === null) return null;
    out.block = block;
  }
  return out;
}

const TONES: ReadonlySet<unknown> = new Set(["open", "fixed", "draft"]);

function readMark(value: unknown): CommentMark | null {
  if (typeof value !== "object" || value === null) return null;
  const m = value as { [K in keyof CommentMark]?: unknown };
  if (typeof m.id !== "string" || m.id.length === 0 || typeof m.entry !== "string" || m.entry.length === 0 || !TONES.has(m.tone)) return null;
  const mark: CommentMark = {
    id: m.id,
    entry: m.entry,
    locale: typeof m.locale === "string" ? m.locale : null,
    path: typeof m.path === "string" && m.path.length > 0 ? m.path : null,
    tone: m.tone as CommentTone,
  };
  for (const key of ["quote", "before", "after", "label", "name"] as const) {
    const text = m[key];
    if (typeof text === "string") mark[key] = text;
  }
  return mark;
}

/** Reads a comments message: null for anything else, or another version of the protocol. A mark that can't be read is left out. */
export function readComments(data: unknown): CommentsMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as { [K in keyof CommentsMessage]?: unknown };
  if (m.type !== "aronia:comments" || m.version !== PREVIEW_PROTOCOL_VERSION || !Array.isArray(m.marks)) return null;
  const messages: CommentsMessage["messages"] = {};
  if (typeof m.messages === "object" && m.messages !== null) {
    for (const key of ["comment", "list"] as const) {
      const text = (m.messages as Record<string, unknown>)[key];
      if (typeof text === "string") messages[key] = text;
    }
  }
  return {
    type: "aronia:comments",
    version: PREVIEW_PROTOCOL_VERSION,
    marks: m.marks.slice(0, MAX_COMMENT_MARKS).map(readMark).filter((mark) => mark !== null),
    chosen: typeof m.chosen === "string" ? m.chosen : null,
    select: m.select === true,
    ...(typeof m.scale === "number" && m.scale > 0 && m.scale <= 1 ? { scale: m.scale } : {}),
    messages,
  };
}

// ---- What the page's messages say, read by the admin ----

/** A region clicked in the preview: the entry, locale and path its `editable()` attribute names. */
export interface FocusRequest {
  entry: string;
  locale: string;
  path: string;
  /** Where the region is in the frame's own pixels (an overlay that opens fields, M23). */
  rect?: RegionRect | null;
  /** The person asked for the field itself: a double-click, Enter or Alt-click (M23). */
  open?: boolean;
  /** Where in the text they clicked; none from the keyboard and from an older overlay. */
  caret?: CaretPlace;
}

/**
 * What the page says about the region of the field open over it (`aronia:region`, M23): where it is now (`rect`, null
 * while the page doesn't show it), or that the person clicked outside every region or pressed Escape there (`ended`).
 */
export interface RegionUpdate {
  entry: string;
  path: string;
  rect: RegionRect | null;
  ended: "away" | "escape" | null;
}

/**
 * A region's text edited in place on the page (`aronia:edit`): `start`, each `input`, then `commit` (carrying the final
 * value, M17-C2) or `cancel`.
 */
export interface PageEdit {
  entry: string;
  locale: string;
  path: string;
  value: string;
  phase: EditMessage["phase"];
}

const EDIT_PHASES: ReadonlySet<string> = new Set(["start", "input", "commit", "cancel"]);

/** Where a page is (`aronia:scroll` from it, `aronia:scrollTo` to the other frame): anchors, nearest first, and how far down it is (0 to 1). */
export interface ScrollPosition {
  anchors: ScrollAnchor[];
  ratio: number;
}

/** Text double-clicked while browsing (`aronia:offer`): its field, the region's place, the word's, and where in the text. */
export type EditOffer = NonNullable<OfferMessage["offer"]>;

/** A message from the preview, read. */
export type PreviewMessage =
  | { kind: "ready"; path: string; features: string[] }
  | { kind: "focus"; focus: FocusRequest }
  | { kind: "edit"; edit: PageEdit }
  | { kind: "point"; on: boolean }
  | { kind: "region"; region: RegionUpdate }
  | { kind: "offer"; offer: EditOffer | null }
  | { kind: "scroll"; scroll: ScrollPosition }
  | { kind: "selection"; selection: CommentSelection | null; write: boolean }
  | { kind: "chosen"; id: string | null; marker: boolean }
  | { kind: "marks"; found: string[]; entries: string[]; chosen: MarksMessage["chosen"] };

/** Reads the place in a focus message; undefined for anything else (an older overlay sends none). */
export function readCaretPlace(data: unknown): CaretPlace | undefined {
  if (typeof data !== "object" || data === null) return undefined;
  const m = data as { [key in keyof CaretPlace]?: unknown };
  const count = (n: unknown): n is number => typeof n === "number" && Number.isInteger(n) && n >= 0;
  if (typeof m.text !== "string" || !count(m.nth) || !count(m.at) || !count(m.from) || !count(m.to)) return undefined;
  const { length } = m.text;
  if (m.at > length || m.from > m.at || m.to < m.at || m.to > length) return undefined;
  return { text: m.text, nth: m.nth, at: m.at, from: m.from, to: m.to, ...(m.select === true ? { select: true as const } : {}) };
}

function readSelection(value: unknown): CommentSelection | null {
  if (typeof value !== "object" || value === null) return null;
  const s = value as { [K in keyof CommentSelection]?: unknown };
  const rect = readRect(s.rect);
  if (rect === null) return null;
  // Half an emoji is no text a request can carry, whoever cut it.
  const whole = (text: string) => text.replace(/\p{Surrogate}/gu, "");
  const side = (text: unknown, fromEnd: boolean) => (typeof text === "string" ? cutText(whole(text), QUOTE_CONTEXT, fromEnd) : "");
  const addressed = typeof s.entry === "string" && s.entry.length > 0 && typeof s.locale === "string" && typeof s.path === "string" && s.path.length > 0;
  if (!addressed) return { entry: null, locale: null, path: null, quote: null, before: "", after: "", rect };
  const quote = typeof s.quote === "string" && whole(s.quote).trim().length > 0 ? cutText(whole(s.quote), QUOTE_LENGTH) : null;
  return { entry: s.entry as string, locale: s.locale as string, path: s.path as string, quote, before: quote === null ? "" : side(s.before, true), after: quote === null ? "" : side(s.after, false), rect };
}

/**
 * Reads a message from the preview: `aronia:ready` (with the page's path and what the overlay does beyond focus and
 * highlight, its `features`), `aronia:focus`, `aronia:edit`, `aronia:point`, `aronia:region`, `aronia:offer`, `aronia:scroll`
 * (M24, the person scrolled the page), `aronia:selection`, `aronia:chosen` or `aronia:marks`; null for anything else.
 */
export function readPreviewMessage(data: unknown): PreviewMessage | null {
  if (typeof data !== "object" || data === null) return null;
  const m = data as {
    type?: unknown;
    version?: unknown;
    entry?: unknown;
    locale?: unknown;
    path?: unknown;
    features?: unknown;
    value?: unknown;
    phase?: unknown;
    on?: unknown;
    rect?: unknown;
    caret?: unknown;
    open?: unknown;
    ended?: unknown;
    anchors?: unknown;
    ratio?: unknown;
    offer?: unknown;
    selection?: unknown;
    write?: unknown;
    id?: unknown;
    marker?: unknown;
    found?: unknown;
    entries?: unknown;
    chosen?: unknown;
  };
  if (m.version !== PREVIEW_PROTOCOL_VERSION) return null;
  if (m.type === "aronia:selection") {
    const selection = m.selection === null ? null : readSelection(m.selection);
    return selection === null && m.selection !== null ? null : { kind: "selection", selection, write: m.write === true };
  }
  if (m.type === "aronia:chosen") return m.id === null || (typeof m.id === "string" && m.id.length > 0) ? { kind: "chosen", id: m.id, marker: m.marker === true } : null;
  if (m.type === "aronia:marks") {
    if (!Array.isArray(m.found)) return null;
    const at = m.chosen as { id?: unknown; rect?: unknown } | null | undefined;
    const rect = typeof at === "object" && at !== null ? readRect(at.rect) : null;
    return {
      kind: "marks",
      found: m.found.filter((id): id is string => typeof id === "string").slice(0, MAX_COMMENT_MARKS),
      entries: Array.isArray(m.entries) ? m.entries.filter((id): id is string => typeof id === "string" && id.length > 0).slice(0, MAX_SHOWN_ENTRIES) : [],
      chosen: rect !== null && typeof at?.id === "string" ? { id: at.id, rect } : null,
    };
  }
  if (m.type === "aronia:offer") {
    if (m.offer === null) return { kind: "offer", offer: null };
    if (typeof m.offer !== "object") return null;
    const o = m.offer as { [K in keyof EditOffer]?: unknown };
    const [word, caret] = [readRect(o.word), readCaretPlace(o.caret)];
    if (typeof o.entry !== "string" || typeof o.locale !== "string" || typeof o.path !== "string" || o.entry.length === 0 || o.path.length === 0 || word === null || !caret) return null;
    return { kind: "offer", offer: { entry: o.entry, locale: o.locale, path: o.path, rect: readRect(o.rect), word, caret } };
  }
  if (m.type === "aronia:scroll") {
    const scroll = readPosition(m);
    return scroll === null ? null : { kind: "scroll", scroll };
  }
  // The overlay ended pointing itself (Escape there): M22-A.
  if (m.type === "aronia:point" && typeof m.on === "boolean") return { kind: "point", on: m.on };
  if (m.type === "aronia:ready") {
    const features = Array.isArray(m.features) ? m.features.filter((f): f is string => typeof f === "string") : [];
    return { kind: "ready", path: typeof m.path === "string" && m.path.startsWith("/") ? m.path : "/", features };
  }
  if (m.type === "aronia:focus" && typeof m.entry === "string" && typeof m.locale === "string" && typeof m.path === "string" && m.entry.length > 0 && m.path.length > 0) {
    const caret = readCaretPlace(m.caret);
    return { kind: "focus", focus: { entry: m.entry, locale: m.locale, path: m.path, ...(m.rect !== undefined ? { rect: readRect(m.rect) } : {}), ...(m.open === true ? { open: true } : {}), ...(caret ? { caret } : {}) } };
  }
  if (m.type === "aronia:region" && typeof m.entry === "string" && typeof m.path === "string") {
    return { kind: "region", region: { entry: m.entry, path: m.path, rect: readRect(m.rect), ended: m.ended === "away" || m.ended === "escape" ? m.ended : null } };
  }
  if (
    m.type === "aronia:edit" &&
    typeof m.entry === "string" &&
    typeof m.locale === "string" &&
    typeof m.path === "string" &&
    typeof m.value === "string" &&
    typeof m.phase === "string" &&
    EDIT_PHASES.has(m.phase) &&
    m.entry.length > 0 &&
    m.path.length > 0
  ) {
    return { kind: "edit", edit: { entry: m.entry, locale: m.locale, path: m.path, value: m.value, phase: m.phase as PageEdit["phase"] } };
  }
  return null;
}
