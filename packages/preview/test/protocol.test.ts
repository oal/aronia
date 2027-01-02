// The preview protocol (docs/spec/07-frontend.md#the-admin-preview-pane): every message read back by the other side as it was
// sent, and nothing read from another version or a malformed message. What either side sends is held by its own tests.
import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import {
  FINGERPRINT_LENGTH,
  MAX_ANCHORS,
  MAX_BLOCKS,
  MAX_COMMENT_MARKS,
  PREVIEW_PROTOCOL_VERSION,
  readBrowse,
  readComments,
  readFields,
  readHighlight,
  readOpened,
  readOutline,
  readPatch,
  readPoint,
  readPreviewMessage,
  readScrollTo,
  type AdminMessage,
  type BrowseMessage,
  type ChosenMessage,
  type CommentsMessage,
  type EditMessage,
  type FieldsMessage,
  type FocusMessage,
  type HighlightMessage,
  type MarksMessage,
  type OfferMessage,
  type OpenedMessage,
  type OutlineMessage,
  type PatchMessage,
  type PointMessage,
  type PreviewMessage,
  type ReadyMessage,
  type RegionMessage,
  type ScrollMessage,
  type ScrollToMessage,
  type SelectionMessage,
} from "../src/protocol.js";

const version = PREVIEW_PROTOCOL_VERSION;
const ref = { entry: "e1", locale: "en", path: "sections[k:a].headline" };
const rect = { x: 1, y: -2, width: 30, height: 4.5 };
const anchor = { entry: "e1", path: "body", occurrence: 2, text: "Second block", offset: -40, height: 120 };
const block = { path: "body", text: "Second block", occurrence: 1 };

const caret = { text: "Second block", nth: 0, at: 8, from: 7, to: 12, select: true as const };

/** A message as `postMessage` delivers it. */
const sent = (message: object): unknown => structuredClone(message);

const highlight: HighlightMessage = { type: "aronia:highlight", version, entry: "e1", path: "body" };
const fields: FieldsMessage = {
  type: "aronia:fields",
  version,
  entry: "e1",
  locale: null,
  editable: [{ path: "title", label: "Title", multiLine: false }],
  messages: { start: "s", startMultiLine: "sm", commit: "c", cancel: "x", linkHint: "l", followHint: "f" },
  open: "tap",
};
const patch: PatchMessage = { type: "aronia:patch", version, entry: "e1", locale: null, path: "title", previous: "", value: "Hi" };
const point: PointMessage = { type: "aronia:point", version, on: true };
const browse: BrowseMessage = { type: "aronia:browse", version, on: true, offer: true };
const opened: OpenedMessage = { type: "aronia:opened", version, ref };
const outline: OutlineMessage = {
  type: "aronia:outline",
  version,
  entries: [{ entry: "e1", paths: ["body"], blocks: [block], current: 0, currentPath: "body[k:q]" }, { entry: "e2" }],
  style: "dashed",
  labels: { e1: "The article" },
};
const scrollTo: ScrollToMessage = { type: "aronia:scrollTo", version, anchors: [anchor], ratio: 0.4, entry: "e1", path: "body", block };

const comments: CommentsMessage = {
  type: "aronia:comments",
  version,
  marks: [
    { id: "c1", entry: "e1", locale: "en", path: "body", quote: "before the cruise ships", before: "early, ", after: ", and", tone: "open", label: "KN · 2", name: "Comment from Kari Nes" },
    { id: "c2", entry: "e1", locale: null, path: null, tone: "fixed" },
  ],
  chosen: "c1",
  select: true,
  messages: { comment: "Comment", list: "Comments" },
};

const readers: Record<AdminMessage["type"], (data: unknown) => AdminMessage | null> = {
  "aronia:highlight": readHighlight,
  "aronia:fields": readFields,
  "aronia:patch": readPatch,
  "aronia:point": readPoint,
  "aronia:browse": readBrowse,
  "aronia:opened": readOpened,
  "aronia:outline": readOutline,
  "aronia:scrollTo": readScrollTo,
  "aronia:comments": readComments,
};
const fromAdmin: AdminMessage[] = [highlight, fields, patch, point, browse, opened, outline, scrollTo, comments];

const ready: ReadyMessage = { type: "aronia:ready", version, path: "/news", features: ["stega", "patch"] };
const focus: FocusMessage = { type: "aronia:focus", version, ...ref, rect, open: true, caret };
const edit: EditMessage = { type: "aronia:edit", version, ...ref, value: "Hello", phase: "input" };
const region: RegionMessage = { type: "aronia:region", version, ...ref, rect, ended: "away" };
const scroll: ScrollMessage = { type: "aronia:scroll", version, anchors: [anchor], ratio: 0.4 };
const offer: OfferMessage = { type: "aronia:offer", version, offer: { ...ref, rect, word: rect, caret } };
const selection = { ...ref, quote: "Hello", before: "", after: " there", rect };
const wholePage = { entry: null, locale: null, path: null, quote: null, before: "", after: "", rect };
const pointEnded: PointMessage = { type: "aronia:point", version, on: false };
const fromPage: [{ type: string }, PreviewMessage][] = [
  [ready, { kind: "ready", path: "/news", features: ["stega", "patch"] }],
  [focus, { kind: "focus", focus: { ...ref, rect, open: true, caret } }],
  [edit, { kind: "edit", edit: { ...ref, value: "Hello", phase: "input" } }],
  [region, { kind: "region", region: { entry: ref.entry, path: ref.path, rect, ended: "away" } }],
  [scroll, { kind: "scroll", scroll: { anchors: [anchor], ratio: 0.4 } }],
  [pointEnded, { kind: "point", on: false }],
  [offer, { kind: "offer", offer: { ...ref, rect, word: rect, caret } }],
  [{ type: "aronia:offer", version, offer: null } as { type: string }, { kind: "offer", offer: null }],
  [{ type: "aronia:selection", version, selection } satisfies SelectionMessage as { type: string }, { kind: "selection", selection, write: false }],
  [{ type: "aronia:selection", version, selection: wholePage } satisfies SelectionMessage as { type: string }, { kind: "selection", selection: wholePage, write: false }],
  [{ type: "aronia:selection", version, selection: null, write: true } satisfies SelectionMessage as { type: string }, { kind: "selection", selection: null, write: true }],
  [{ type: "aronia:chosen", version, id: "c1", marker: true } satisfies ChosenMessage as { type: string }, { kind: "chosen", id: "c1", marker: true }],
  [{ type: "aronia:chosen", version, id: null } satisfies ChosenMessage as { type: string }, { kind: "chosen", id: null, marker: false }],
  [{ type: "aronia:marks", version, found: ["c1"], entries: ["e1"], chosen: { id: "c1", rect } } satisfies MarksMessage as { type: string }, { kind: "marks", found: ["c1"], entries: ["e1"], chosen: { id: "c1", rect } }],
  [{ type: "aronia:marks", version, found: [], entries: [], chosen: null } satisfies MarksMessage as { type: string }, { kind: "marks", found: [], entries: [], chosen: null }],
];

describe("the protocol module", () => {
  it("is version 2 on the wire, with the limits deployed sites have", () => {
    expect(PREVIEW_PROTOCOL_VERSION).toBe(2);
    expect([MAX_ANCHORS, MAX_BLOCKS, FINGERPRINT_LENGTH]).toEqual([24, 64, 64]);
  });

  it("imports nothing, so the admin takes no overlay code with it", () => {
    const source = readFileSync(new URL("../src/protocol.ts", import.meta.url), "utf8");
    // A static import, an import or re-export over several lines, and a dynamic import.
    const imports = /^\s*import\b|\bfrom\s*["']|\bimport\s*\(/m;
    for (const taken of ['import "./x.js";', 'import {\n  a,\n} from "./x.js";', 'export {\n  a,\n} from "./x.js";', 'export * from "./x.js";', 'const x = await import("./x.js");']) expect(taken).toMatch(imports);
    expect(source).not.toMatch(imports);
    // This file runs without a DOM.
    expect(typeof document).toBe("undefined");
  });
});

describe("from the admin to the page", () => {
  it.each(fromAdmin.map((m) => [m.type, m] as const))("reads %s back as it was sent, and by no other reader", (type, message) => {
    for (const [name, read] of Object.entries(readers)) expect(read(sent(message))).toEqual(name === type ? message : null);
  });

  it("reads what clears a highlight, an outline and the open field", () => {
    for (const message of [
      { type: "aronia:highlight", version, entry: null },
      { type: "aronia:opened", version, ref: null },
      { type: "aronia:outline", version, entries: [], style: "solid", labels: {} },
    ] as AdminMessage[])
      expect(readers[message.type](sent(message))).toEqual(message);
  });

  it.each(fromAdmin.map((m) => [m.type, m] as const))("ignores %s of another version, and what isn't a message", (type, message) => {
    const read = readers[type];
    for (const other of [1, 3, "2", undefined]) expect(read({ ...message, version: other })).toBeNull();
    for (const other of [null, undefined, "aronia", 2, [], {}]) expect(read(other)).toBeNull();
  });

  it.each<[AdminMessage, object]>([
    [highlight, { entry: 1 }],
    [highlight, { path: 1 }],
    [fields, { entry: "" }],
    [fields, { locale: 1 }],
    [fields, { editable: "title" }],
    [patch, { entry: "" }],
    [patch, { locale: undefined }],
    [patch, { path: "" }],
    [patch, { value: 1 }],
    [patch, { previous: undefined }],
    [point, { on: "yes" }],
    [opened, { ref: "e1" }],
    [opened, { ref: { ...ref, path: "" } }],
    [opened, { ref: { ...ref, locale: null } }],
    [outline, { entries: {} }],
    [outline, { entries: [null] }],
    [outline, { entries: [{ entry: "" }] }],
    [outline, { entries: [{ entry: "e1", paths: [""] }] }],
    [outline, { entries: [{ entry: "e1", blocks: [{ ...block, occurrence: -1 }] }] }],
    [outline, { entries: [{ entry: "e1", blocks: [block], current: 0.5 }] }],
    [outline, { entries: [{ entry: "e1", current: 0 }] }],
    [outline, { entries: [{ entry: "e1", currentPath: "" }] }],
    [scrollTo, { anchors: undefined }],
    [scrollTo, { ratio: Number.NaN }],
    [scrollTo, { anchors: [{ ...anchor, height: -1 }] }],
    [scrollTo, { path: "" }],
    [scrollTo, { block: { ...block, text: "" } }],
  ])("refuses a malformed $type: %j", (message, wrong) => {
    expect(readers[message.type]({ ...message, ...wrong })).toBeNull();
  });

  it("leaves out what it doesn't know in a fields message, as a newer admin may send it", () => {
    const read = readFields({ ...fields, editable: [null, { path: "" }, { path: "title" }], messages: { start: 1, commit: "c", later: "x" }, open: "hover" });
    expect(read).toEqual({ type: "aronia:fields", version, entry: "e1", locale: null, editable: [{ path: "title", label: "title", multiLine: false }], messages: { commit: "c" } });
  });
});

describe("from the page to the admin", () => {
  it.each(fromPage.map(([message, read]) => [message.type, message, read] as const))("reads %s", (_, message, read) => {
    expect(readPreviewMessage(sent(message))).toEqual(read);
  });

  it.each(fromPage.map(([message]) => [message.type, message] as const))("ignores %s of another version", (_, message) => {
    for (const other of [1, 3, "2", undefined]) expect(readPreviewMessage({ ...message, version: other })).toBeNull();
  });

  it("ignores what isn't a message, and the admin's own", () => {
    for (const other of [null, undefined, "aronia", 2, [], {}, { version }, { version, type: "aronia:later" }]) expect(readPreviewMessage(other)).toBeNull();
    for (const message of fromAdmin.filter((m) => m.type !== "aronia:point")) expect(readPreviewMessage(message)).toBeNull();
  });

  it.each<[{ type: string }, object]>([
    [focus, { entry: "" }],
    [focus, { locale: null }],
    [focus, { path: "" }],
    [edit, { entry: "" }],
    [edit, { path: "" }],
    [edit, { value: 1 }],
    [edit, { phase: "paused" }],
    [region, { entry: 1 }],
    [region, { path: null }],
    [pointEnded, { on: 0 }],
    [scroll, { anchors: "x" }],
    [scroll, { ratio: Number.POSITIVE_INFINITY }],
    [scroll, { anchors: [{ ...anchor, entry: "" }] }],
    [scroll, { anchors: [{ ...anchor, occurrence: 0.5 }] }],
    [scroll, { anchors: [{ ...anchor, offset: "0" }] }],
    [scroll, { anchors: [{ ...anchor, text: 1 }] }],
    [{ type: "aronia:selection" }, { version, selection: { ...selection, rect: null } }],
    [{ type: "aronia:selection" }, { version, selection: "Hello" }],
    [{ type: "aronia:chosen" }, { version, id: "" }],
    [{ type: "aronia:marks" }, { version, found: "c1" }],
  ])("refuses a malformed $type: %j", (message, wrong) => {
    expect(readPreviewMessage({ ...message, ...wrong })).toBeNull();
  });

  it("reads an older overlay's messages, which name no features, place or height", () => {
    expect(readPreviewMessage({ type: "aronia:ready", version })).toEqual({ kind: "ready", path: "/", features: [] });
    expect(readPreviewMessage({ type: "aronia:ready", version, path: "https://evil.example.net", features: ["patch", 1] })).toEqual({ kind: "ready", path: "/", features: ["patch"] });
    expect(readPreviewMessage({ type: "aronia:focus", version, ...ref })).toEqual({ kind: "focus", focus: ref });
    expect(readPreviewMessage({ type: "aronia:focus", version, ...ref, rect: { x: 1 }, open: "yes" })).toEqual({ kind: "focus", focus: { ...ref, rect: null } });
    expect(readPreviewMessage({ type: "aronia:region", version, ...ref })).toEqual({ kind: "region", region: { entry: ref.entry, path: ref.path, rect: null, ended: null } });
    const { height: _, text: __, ...old } = anchor;
    expect(readPreviewMessage({ type: "aronia:scroll", version, anchors: [old], ratio: 0 })).toEqual({ kind: "scroll", scroll: { anchors: [{ ...old, text: null, height: 0 }], ratio: 0 } });
  });
});

describe("the limits", () => {
  it("leaves out a comment that can't be read and those past the limit, and cuts a quote that is too long", () => {
    const marks = Array.from({ length: MAX_COMMENT_MARKS + 5 }, (_, i) => ({ id: `c${i}`, entry: "e1", locale: null, path: null, tone: "open" }));
    expect(readComments({ ...comments, marks })?.marks).toHaveLength(MAX_COMMENT_MARKS);
    expect([0.5, 1, 0, -1, 2, Number.NaN, "1"].map((scale) => readComments({ ...comments, scale })?.scale)).toEqual([0.5, 1, undefined, undefined, undefined, undefined, undefined]);
    expect(readComments({ ...comments, marks: [{ id: "" }, null, { id: "c", entry: "e", tone: "loud" }, marks[0]] })?.marks).toEqual([marks[0]]);
    const read = readPreviewMessage({ type: "aronia:selection", version, selection: { ...selection, quote: "x".repeat(600), before: "y".repeat(99) } });
    expect(read).toMatchObject({ selection: { quote: "x".repeat(500), before: "y".repeat(32) } });
    // What is beside the quote is what is nearest to it, in whole characters, whatever an overlay sent.
    const cut = readPreviewMessage({ type: "aronia:selection", version, selection: { ...selection, quote: `${"x".repeat(499)}😀`, before: `\ude00${"y".repeat(20)}😀${"z".repeat(31)}`, after: `${"z".repeat(31)}😀` } });
    expect(cut).toMatchObject({ selection: { quote: "x".repeat(499), before: "z".repeat(31), after: "z".repeat(31) } });
    // A quote without an address says nothing of whose words they are.
    expect(readPreviewMessage({ type: "aronia:selection", version, selection: { ...selection, path: "" } })).toMatchObject({ selection: wholePage });
  });

  const many = Array.from({ length: 100 }, (_, i) => ({ ...anchor, occurrence: i }));
  const long = "x".repeat(FINGERPRINT_LENGTH + 1);

  it("holds a position to its anchors, their text and a ratio from 0 to 1, the same both ways", () => {
    const wire = { version, anchors: many.map((a) => ({ ...a, text: long })), ratio: 7 };
    const read = readScrollTo({ type: "aronia:scrollTo", ...wire })!;
    expect(read.anchors).toEqual(many.slice(0, MAX_ANCHORS).map((a) => ({ ...a, text: "x".repeat(FINGERPRINT_LENGTH) })));
    expect(read.ratio).toBe(1);
    expect(readPreviewMessage({ type: "aronia:scroll", ...wire })).toEqual({ kind: "scroll", scroll: { anchors: read.anchors, ratio: 1 } });
    expect(readScrollTo({ type: "aronia:scrollTo", version, anchors: [], ratio: -1 })?.ratio).toBe(0);
  });

  it("holds an outline to its blocks, and refuses a block's text that is too long to be a fingerprint", () => {
    const blocks = many.map((_, i) => ({ ...block, occurrence: i }));
    const read = (entry: object) => readOutline({ ...outline, entries: [{ entry: "e1", ...entry }] });
    expect(read({ blocks, current: MAX_BLOCKS - 1 })?.entries).toEqual([{ entry: "e1", blocks: blocks.slice(0, MAX_BLOCKS), current: MAX_BLOCKS - 1 }]);
    // The current one is past the limit: none is.
    expect(read({ blocks, current: MAX_BLOCKS })?.entries).toEqual([{ entry: "e1", blocks: blocks.slice(0, MAX_BLOCKS) }]);
    expect(read({ blocks: [{ ...block, text: long.slice(1) }] })).not.toBeNull();
    expect(read({ blocks: [{ ...block, text: long }] })).toBeNull();
    expect(readScrollTo({ ...scrollTo, block: { ...block, text: long } })).toBeNull();
  });
});
