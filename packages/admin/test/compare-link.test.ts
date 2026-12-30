// Comparing two frames, the admin's side of the protocol (M24, docs/spec/07-frontend.md#comparing-two-frames-m24): the
// channel outlines a changeset's changed regions and scrolls a frame only where its overlay names `compare`, outlines
// again after every load, reads where the page is (`aronia:scroll`), and a link can ask for a static frame.
import { PREVIEW_PROTOCOL_VERSION } from "@aronia-cms/preview/protocol";
import { describe, expect, it } from "vitest";
import { PreviewChannel, previewLink, readPreviewMessage, type OutlineSet } from "../src/editor/preview/link";

const ORIGIN = "https://www.example.com";

function channel() {
  const sent: { type: string; [key: string]: unknown }[] = [];
  const c = new PreviewChannel(ORIGIN, (run) => run());
  c.attach({ contentWindow: { postMessage: (m: never) => sent.push(m) } } as unknown as HTMLIFrameElement);
  return { c, sent };
}

const set: OutlineSet = { entries: [{ entry: "a1", paths: ["body"] }, { entry: "au" }], style: "dashed", labels: { a1: "The article" } };

describe("the protocol on the wire", () => {
  it("is version 2, written out: a deployed site's overlay ignores any other", () => {
    const { c, sent } = channel();
    c.ready(["point", "open", "compare"]);
    c.highlight({ entry: null });
    c.point(true);
    c.opened(null);
    c.outline(set);
    c.reveal("a1");
    expect(sent.map((m) => [m.type, m.version])).toEqual([["aronia:highlight", 2], ["aronia:point", 2], ["aronia:opened", 2], ["aronia:outline", 2], ["aronia:scrollTo", 2]]);
    expect(readPreviewMessage({ type: "aronia:ready", version: PREVIEW_PROTOCOL_VERSION, path: "/" })).toEqual({ kind: "ready", path: "/", features: [] });
    expect(readPreviewMessage({ type: "aronia:ready", version: 3, path: "/" })).toBeNull();
  });
});

describe("the channel (M24)", () => {
  it("sends an older overlay nothing of comparing, and says so", () => {
    const { c, sent } = channel();
    c.ready(["stega", "patch", "edit", "point", "open"]);
    expect(c.outline(set)).toBe(false);
    expect(c.scrollTo({ anchors: [], ratio: 0.5 })).toBe(false);
    expect(sent).toEqual([]);
  });

  it("outlines where the overlay compares, again after every load, and clears with an empty set", () => {
    const { c, sent } = channel();
    c.outline(set);
    expect(sent).toEqual([]);
    c.ready(["compare"]);
    expect(sent).toEqual([{ type: "aronia:outline", version: PREVIEW_PROTOCOL_VERSION, entries: [{ entry: "a1", paths: ["body"] }, { entry: "au" }], style: "dashed", labels: { a1: "The article" } }]);
    sent.length = 0;
    c.ready(["compare"]);
    expect(sent.map((m) => m.type)).toEqual(["aronia:outline"]);
    sent.length = 0;
    expect(c.outline(null)).toBe(true);
    expect(sent).toEqual([{ type: "aronia:outline", version: PREVIEW_PROTOCOL_VERSION, entries: [], style: "solid", labels: {} }]);
    sent.length = 0;
    c.ready(["compare"]);
    expect(sent).toEqual([]);
  });

  it("scrolls a frame to where the other is (the ratio kept in 0..1, offsets in pixels as said), and brings an entry into view", () => {
    const { c, sent } = channel();
    c.ready(["compare"]);
    c.scrollTo({ anchors: [{ entry: "a1", path: "body", occurrence: 2, text: "Second block", offset: -40, height: 120 }], ratio: 1.4 });
    expect(sent).toEqual([{ type: "aronia:scrollTo", version: PREVIEW_PROTOCOL_VERSION, anchors: [{ entry: "a1", path: "body", occurrence: 2, text: "Second block", offset: -40, height: 120 }], ratio: 1 }]);
    sent.length = 0;
    expect(c.reveal("au")).toBe(true);
    expect(sent).toEqual([{ type: "aronia:scrollTo", version: PREVIEW_PROTOCOL_VERSION, anchors: [], ratio: 0, entry: "au" }]);
    c.ready([]);
    expect(c.reveal("au")).toBe(false);
  });

  it("reads where the page is, and nothing malformed", () => {
    const anchor = { entry: "a1", path: "body", occurrence: 0, text: null, offset: 1500, height: 300 };
    expect(readPreviewMessage({ type: "aronia:scroll", version: PREVIEW_PROTOCOL_VERSION, anchors: [anchor], ratio: 0.3 })).toEqual({
      kind: "scroll",
      scroll: { anchors: [anchor], ratio: 0.3 },
    });
    expect(readPreviewMessage({ type: "aronia:scroll", version: PREVIEW_PROTOCOL_VERSION, anchors: [{ ...anchor, height: -1 }], ratio: 0 })).toBeNull();
    expect(readPreviewMessage({ type: "aronia:scroll", version: 1, anchors: [], ratio: 0 })).toBeNull();
    expect(readPreviewMessage({ type: "aronia:scroll", version: PREVIEW_PROTOCOL_VERSION, anchors: [{ ...anchor, occurrence: -1 }], ratio: 0 })).toBeNull();
    expect(readPreviewMessage({ type: "aronia:scroll", version: PREVIEW_PROTOCOL_VERSION, anchors: [{ ...anchor, entry: "" }], ratio: 0 })).toBeNull();
    expect(readPreviewMessage({ type: "aronia:scroll", version: PREVIEW_PROTOCOL_VERSION, anchors: "x", ratio: 0 })).toBeNull();
    expect(readPreviewMessage({ type: "aronia:scroll", version: PREVIEW_PROTOCOL_VERSION, anchors: [], ratio: Number.NaN })).toBeNull();
  });
});

describe("a static frame's link (M24)", () => {
  it("says static in the fragment, beside the admin's origin and the slot", () => {
    const template = "https://www.example.com/__aronia/preview?x=1#token={token}";
    expect(previewLink(template, "arp_abc", "/en", "https://cms.example.com", "SlotA1234", null, { static: true })).toBe(
      "https://www.example.com/__aronia/preview?x=1&path=%2Fen#token=arp_abc&admin=https%3A%2F%2Fcms.example.com&slot=SlotA1234&static=1",
    );
    expect(previewLink(template, "arp_abc", "/en", null, "SlotA1234")).not.toContain("static");
  });

  it("adds compare=1 to a comparison frame's link, beside the admin's origin and the slot", () => {
    const template = "https://www.example.com/__aronia/preview?x=1#token={token}";
    expect(previewLink(template, "arp_abc", "/en", "https://cms.example.com", "SlotA1234", null, { compare: true })).toBe(
      "https://www.example.com/__aronia/preview?x=1&path=%2Fen#token=arp_abc&admin=https%3A%2F%2Fcms.example.com&slot=SlotA1234&compare=1",
    );
    expect(previewLink(template, "arp_abc", "/en", null, "SlotA1234")).not.toContain("compare");
  });
});

describe("the channel's blocks (M24)", () => {
  const blocks = [
    { path: "body", text: "First block", occurrence: 0 },
    { path: "body", text: "Second block", occurrence: 1 },
  ];
  const withBlocks: OutlineSet = { entries: [{ entry: "a1", paths: ["body"], blocks, current: 1 }], style: "solid", labels: {} };

  it("sends blocks and the current one, and a path or block scroll target, only to an overlay that names blocks", () => {
    const { c, sent } = channel();
    c.ready(["compare", "blocks"]);
    c.outline(withBlocks);
    expect(sent.at(-1)).toEqual({ type: "aronia:outline", version: PREVIEW_PROTOCOL_VERSION, entries: [{ entry: "a1", paths: ["body"], blocks, current: 1 }], style: "solid", labels: {} });
    c.reveal("a1", "body", blocks[0]!);
    expect(sent.at(-1)).toEqual({ type: "aronia:scrollTo", version: PREVIEW_PROTOCOL_VERSION, anchors: [], ratio: 0, entry: "a1", path: "body", block: blocks[0] });
    c.reveal("a1", "body");
    expect(sent.at(-1)).toEqual({ type: "aronia:scrollTo", version: PREVIEW_PROTOCOL_VERSION, anchors: [], ratio: 0, entry: "a1", path: "body" });
    // Only blocks up to the cap, and a current index outside them is left out.
    const many = Array.from({ length: 100 }, (_, i) => ({ path: "body", text: `block ${i}`, occurrence: 0 }));
    c.outline({ entries: [{ entry: "a1", blocks: many, current: 80 }], style: "solid", labels: {} });
    const entry = (sent.at(-1) as unknown as { entries: { blocks: unknown[]; current?: number }[] }).entries[0]!;
    expect(entry.blocks).toHaveLength(64);
    expect(entry.current).toBeUndefined();
  });

  it("sends an older overlay (no blocks) the same outline and scroll target it got before, without blocks", () => {
    const { c, sent } = channel();
    c.ready(["compare"]);
    c.outline(withBlocks);
    expect(sent.at(-1)).toEqual({ type: "aronia:outline", version: PREVIEW_PROTOCOL_VERSION, entries: [{ entry: "a1", paths: ["body"] }], style: "solid", labels: {} });
    c.reveal("a1", "body", blocks[0]!);
    expect(sent.at(-1)).toEqual({ type: "aronia:scrollTo", version: PREVIEW_PROTOCOL_VERSION, anchors: [], ratio: 0, entry: "a1" });
  });

  it("filters covered rich-text paths and adds component paths/currentPath only where blocks are understood", () => {
    const set: OutlineSet = {
      entries: [{ entry: "a1", paths: ["summary", "body"], coveredPaths: ["body"], componentPaths: ["body[k:q]"], blocks, current: 1, currentPath: "body[k:q]" }],
      style: "solid",
      labels: {},
    };
    const { c, sent } = channel();
    c.ready(["compare", "blocks"]);
    c.outline(set);
    expect(sent.at(-1)).toEqual({
      type: "aronia:outline",
      version: PREVIEW_PROTOCOL_VERSION,
      entries: [{ entry: "a1", paths: ["summary", "body[k:q]"], blocks, current: 1, currentPath: "body[k:q]" }],
      style: "solid",
      labels: {},
    });
    sent.length = 0;
    c.ready(["compare"]);
    expect(sent.at(-1)).toEqual({ type: "aronia:outline", version: PREVIEW_PROTOCOL_VERSION, entries: [{ entry: "a1", paths: ["summary", "body"] }], style: "solid", labels: {} });
  });
});
