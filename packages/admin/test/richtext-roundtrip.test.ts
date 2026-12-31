// The rich-text editor reads and writes Aronia' document format with no converter (docs/spec/13-admin.md#rich-text):
// every shared fixture (tests/fixtures/richtext/valid and the documents of …/markdown, directives as the editor stores
// them) loads into a TipTap editor and comes back the same, apart from what ProseMirror itself normalises: a text node's
// marks in the schema's order and neighbouring text nodes with the same marks joined (both named per fixture below).
import { readdirSync, readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { createElement, type ComponentType } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { Editor, getSchema } from "@tiptap/core";
import { RichText as RichTextView, type RichTextProps } from "@aronia-cms/react";
import type { JsonValue } from "@aronia-cms/client";
import type { RichText } from "@aronia-cms/richtext";
import { describe, expect, it } from "vitest";
import { canonical, isObject, type JsonObject } from "../src/model/diff.js";
import { fromEditorNode, looksLikeMarkdown, markdownToDoc, reduce, toEditorJson, toEditorNode } from "../src/editor/richtext/convert.js";
import { allowedOf, MARKS, richTextExtensions } from "../src/editor/richtext/schema.js";
import { valueAsText } from "../src/editor/leave.js";
import { ReviewLink } from "../src/components/ReviewText.js";

const root = join(dirname(fileURLToPath(import.meta.url)), "../../../tests/fixtures/richtext");

function fixtures(dir: string): { name: string; doc: JsonObject }[] {
  return readdirSync(join(root, dir))
    .filter((f) => f.endsWith(".json"))
    .sort()
    .map((f) => ({ name: `${dir}/${f}`, doc: (JSON.parse(readFileSync(join(root, dir, f), "utf8")) as { doc: JsonObject }).doc }));
}

const allowed = allowedOf(null, ["callout", "codeSample", "divider"]);
const extensions = richTextExtensions({ allowed });
const schema = getSchema(extensions);

/** The fixture's components as the editor stores them: a directive's body in the type's rich-text field, a key each. */
function stored(doc: JsonObject): JsonObject {
  let n = 0;
  const newKey = () => `k${++n}`;
  const content = (doc["content"] as JsonValue[]).map((node): JsonValue => {
    if (!isObject(node) || node["type"] !== "component" || !isObject(node["attrs"])) return node;
    const { key, componentType, fields, body } = node["attrs"];
    const values: JsonObject = { ...(isObject(fields) ? fields : {}) };
    if (body !== undefined) values[componentType === "codeSample" ? "code" : "body"] = body;
    return { type: "component", attrs: { key: typeof key === "string" ? key : newKey(), componentType: componentType ?? null, fields: values } };
  });
  return { ...doc, content };
}

const RANK = new Map<string, number>(MARKS.map((m, i) => [m, i]));

/** What ProseMirror normalises: marks in the schema's order, neighbouring text nodes with the same marks joined. */
function normalised(node: JsonValue): JsonValue {
  if (Array.isArray(node)) {
    const out: JsonValue[] = [];
    for (const child of node.map(normalised)) {
      const last = out[out.length - 1];
      if (isObject(child) && isObject(last) && child["type"] === "text" && last["type"] === "text" && canonical(child["marks"]) === canonical(last["marks"])) {
        out[out.length - 1] = { ...last, text: `${String(last["text"])}${String(child["text"])}` };
      } else out.push(child);
    }
    return out;
  }
  if (!isObject(node)) return node;
  const out: JsonObject = {};
  for (const [k, v] of Object.entries(node)) {
    if (k === "marks" && Array.isArray(v)) out[k] = [...v].sort((a, b) => (RANK.get(String(isObject(a) ? a["type"] : "")) ?? 99) - (RANK.get(String(isObject(b) ? b["type"] : "")) ?? 99));
    else if (k === "attrs" && node["type"] === "component") out[k] = v;
    else out[k] = normalised(v);
  }
  return out;
}

const all = [...fixtures("valid"), ...fixtures("markdown")].map((f) => ({ ...f, doc: stored(f.doc) }));

describe("the editor's schema is the document format", () => {
  it.each(all.map((f) => [f.name, f.doc] as const))("%s loads and comes back", (_name, doc) => {
    const back = fromEditorNode(toEditorNode(schema, doc));
    // What comes back is the format's type (the @aronia-cms/richtext types check what the editor produces).
    const typed: RichText<{ type: string; fields: object }> = back as unknown as RichText<{ type: string; fields: object }>;
    expect(typed.type).toBe("doc");
    expect(canonical(back)).toBe(canonical(normalised(doc)));
  });

  it("names which fixtures ProseMirror normalises (mark order), and nothing else", () => {
    // Every fixture comes back byte for byte except two whose marks come back in the schema's order (link, bold,
    // italic, …): all-nodes' bold link ([bold, link]) and nested-marks' bold italic written ***both*** ([italic, bold]).
    // Marks are a set in the format; the renderers nest them in the order given, so the HTML nests differently only.
    const normalisedOnly = all.filter(({ doc }) => canonical(fromEditorNode(toEditorNode(schema, doc))) !== canonical(doc)).map((f) => f.name);
    expect(normalisedOnly.sort()).toEqual(["markdown/nested-marks.json", "valid/all-nodes.json"]);
  });

  it("loads into a mounted editor and comes back the same, without writing on its own", () => {
    for (const { name, doc } of all) {
      const element = document.createElement("div");
      document.body.append(element);
      let updates = 0;
      const editor = new Editor({ element, extensions, content: toEditorJson(doc), injectCSS: false, onUpdate: () => updates++ });
      expect(canonical(fromEditorNode(editor.state.doc)), name).toBe(canonical(normalised(doc)));
      expect(updates, name).toBe(0);
      editor.destroy();
      element.remove();
    }
  });

  const heading = (level: number, text: string): JsonObject => ({ type: "heading", attrs: { level }, content: [{ type: "text", text }] });
  const paragraph = (text: string): JsonObject => ({ type: "paragraph", content: [{ type: "text", text }] });
  const storedDoc = (...content: JsonObject[]): JsonObject => ({ type: "doc", attrs: { schemaVersion: 1 }, content });
  const typesOf = (node: ReturnType<typeof toEditorNode>) => [...Array(node.childCount)].map((_, index) => node.child(index).type.name);

  it("keeps a paragraph right after a heading and adds no slot", () => {
    const stored = storedDoc(heading(2, "Overview"), paragraph("The first sentence."));
    const loaded = toEditorNode(schema, stored);
    expect(typesOf(loaded)).toEqual(["heading", "paragraph"]);
    expect(loaded.child(1).textContent).toBe("The first sentence.");
    expect(fromEditorNode(loaded)).toEqual(stored);
  });

  it("puts a slot between headings and keeps the paragraph that follows them", () => {
    const stored = storedDoc(heading(2, "Overview"), heading(2, "Details"), paragraph("The details."));
    const loaded = toEditorNode(schema, stored);
    expect(typesOf(loaded)).toEqual(["heading", "paragraph", "heading", "paragraph"]);
    expect(loaded.child(1).textContent).toBe("");
    expect(loaded.child(3).textContent).toBe("The details.");
    expect(fromEditorNode(loaded)).toEqual(stored);
  });

  it("gives headings-only content (and a trailing heading) a slot after every heading, never stored", () => {
    const headingsOnly = storedDoc(heading(2, "Overview"), heading(2, "Details"));
    const loaded = toEditorNode(schema, headingsOnly);
    expect(typesOf(loaded)).toEqual(["heading", "paragraph", "heading", "paragraph"]);
    expect(fromEditorNode(loaded)).toEqual(headingsOnly);

    const trailing = storedDoc(heading(2, "Only"));
    expect(typesOf(toEditorNode(schema, trailing))).toEqual(["heading", "paragraph"]);
    expect(fromEditorNode(toEditorNode(schema, trailing))).toEqual(trailing);
  });

  it("handles heading levels 1 and 3", () => {
    const stored = storedDoc(heading(1, "One"), heading(3, "Three"), paragraph("Text."));
    const loaded = toEditorNode(schema, stored);
    expect(typesOf(loaded)).toEqual(["heading", "paragraph", "heading", "paragraph"]);
    expect(fromEditorNode(loaded)).toEqual(stored);
  });

  it("leaves a document without headings as it is", () => {
    const stored = storedDoc(paragraph("One."), paragraph("Two."));
    const loaded = toEditorNode(schema, stored);
    expect(typesOf(loaded)).toEqual(["paragraph", "paragraph"]);
    expect(fromEditorNode(loaded)).toEqual(stored);
  });

  it.each([
    ["blockquote", { type: "blockquote", content: [paragraph("Quoted.")] }],
    ["bulletList", { type: "bulletList", content: [{ type: "listItem", content: [paragraph("One.")] }] }],
    ["orderedList", { type: "orderedList", content: [{ type: "listItem", content: [paragraph("One.")] }] }],
    ["codeBlock", { type: "codeBlock", content: [{ type: "text", text: "const a = 1;" }] }],
    ["horizontalRule", { type: "horizontalRule" }],
    ["table", { type: "table", content: [{ type: "tableRow", content: [{ type: "tableCell", content: [paragraph("Cell.")] }] }] }],
    ["component", { type: "component", attrs: { key: "c1", componentType: "callout", fields: {} } }],
  ] as [string, JsonObject][])("gives a heading followed by %s a writing slot, never stored", (_name, block) => {
    const stored = storedDoc(heading(2, "Overview"), block);
    const loaded = toEditorNode(schema, stored);
    expect(typesOf(loaded)).toEqual(["heading", "paragraph", loaded.child(2).type.name]);
    expect(loaded.child(1).textContent).toBe("");
    expect(fromEditorNode(loaded)).toEqual(stored);
  });

  it("stores typed text in the slot and drops empty slots", () => {
    const typed = schema.nodes["doc"]!.create(null, [
      schema.nodes["heading"]!.create({ level: 2 }, schema.text("Overview")),
      schema.nodes["paragraph"]!.create(null, schema.text("The first sentence.")),
      schema.nodes["heading"]!.create({ level: 2 }, schema.text("Details")),
      schema.nodes["paragraph"]!.create(),
    ]);
    expect(fromEditorNode(typed)["content"]).toEqual([
      { type: "heading", attrs: { level: 2 }, content: [{ type: "text", text: "Overview" }] },
      { type: "paragraph", content: [{ type: "text", text: "The first sentence." }] },
      { type: "heading", attrs: { level: 2 }, content: [{ type: "text", text: "Details" }] },
    ]);
  });

  it("writes the attributes a node didn't have only when they differ from their defaults", () => {
    const doc = toEditorNode(schema, { type: "doc", attrs: { schemaVersion: 1 }, content: [] });
    expect(fromEditorNode(doc)).toEqual({ type: "doc", attrs: { schemaVersion: 1 }, content: [] });
    const made = schema.nodes["doc"]!.create(null, [
      schema.nodes["heading"]!.create({ level: 2 }, schema.text("New")),
      schema.nodes["orderedList"]!.create({ start: 1 }, schema.nodes["listItem"]!.create(null, schema.nodes["paragraph"]!.create(null, schema.text("a")))),
      schema.nodes["orderedList"]!.create({ start: 4 }, schema.nodes["listItem"]!.create(null, schema.nodes["paragraph"]!.create(null, schema.text("b")))),
      schema.nodes["codeBlock"]!.create(null, schema.text("x")),
    ]);
    expect(fromEditorNode(made)["content"]).toEqual([
      { type: "heading", attrs: { level: 2 }, content: [{ type: "text", text: "New" }] },
      { type: "orderedList", content: [{ type: "listItem", content: [{ type: "paragraph", content: [{ type: "text", text: "a" }] }] }] },
      { type: "orderedList", attrs: { start: 4 }, content: [{ type: "listItem", content: [{ type: "paragraph", content: [{ type: "text", text: "b" }] }] }] },
      { type: "codeBlock", content: [{ type: "text", text: "x" }] },
    ]);
  });
});

describe("a field's restriction", () => {
  const basic = allowedOf({ nodes: ["paragraph"], marks: ["bold", "italic", "link"] }, []);

  it("leaves out of the schema what the field doesn't allow", () => {
    const s = getSchema(richTextExtensions({ allowed: basic }));
    expect(Object.keys(s.nodes).sort()).toEqual(["doc", "paragraph", "text"]);
    expect(Object.keys(s.marks)).toEqual(["link", "bold", "italic"]);
  });

  it("reduces a document to it: headings to paragraphs, lists and tables unwrapped, other marks and components gone", () => {
    const doc = all.find((f) => f.name === "valid/all-nodes.json")!.doc;
    const reduced = reduce(doc, basic);
    const s = getSchema(richTextExtensions({ allowed: basic }));
    const back = fromEditorNode(toEditorNode(s, reduced));
    const types = new Set<string>();
    const marks = new Set<string>();
    const walk = (n: JsonValue) => {
      if (!isObject(n)) return;
      if (typeof n["type"] === "string") types.add(n["type"]);
      for (const m of Array.isArray(n["marks"]) ? n["marks"] : []) if (isObject(m)) marks.add(String(m["type"]));
      for (const c of Array.isArray(n["content"]) ? n["content"] : []) walk(c);
    };
    walk(back);
    expect([...types].sort()).toEqual(["doc", "paragraph", "text"]);
    expect([...marks].sort()).toEqual(["bold", "italic", "link"]);
    // The text is all still there.
    expect(JSON.stringify(back)).toContain("Quoted");
    expect(JSON.stringify(back)).toContain("const a = '<b>';");
  });

  it("reads pasted Markdown with its directives as components the field allows, each with a key", () => {
    const md = "# Title\n\nSome **bold** and `code`.\n\n:::callout{#tip1 tone=tip}\nThe body.\n:::\n\n:::other\n:::";
    const keys = ["n1", "n2"];
    const doc = markdownToDoc(md, allowedOf(null, ["callout"]), { defaults: () => ({ tone: "note" }), bodyField: () => "body" }, () => keys.shift()!, new Set(["tip1"]));
    expect(doc).not.toBeNull();
    const content = doc!["content"] as JsonObject[];
    expect(content.map((n) => n["type"])).toEqual(["heading", "paragraph", "component"]);
    const attrs = content[2]!["attrs"] as JsonObject;
    // The directive's key was taken already: a new one.
    expect(attrs["key"]).toBe("n1");
    expect(attrs["componentType"]).toBe("callout");
    expect((attrs["fields"] as JsonObject)["tone"]).toBe("tip");
    expect(((attrs["fields"] as JsonObject)["body"] as JsonObject)["type"]).toBe("doc");
  });
});

describe("pasted text read as Markdown", () => {
  it("is told apart from plain text", () => {
    expect(looksLikeMarkdown("## Aftercare")).toBe(true);
    expect(looksLikeMarkdown("read [about us](/about) first")).toBe(true);
    expect(looksLikeMarkdown("Feed with **compost**")).toBe(true);
    expect(looksLikeMarkdown("Just a sentence, [with brackets] and (parentheses).")).toBe(false);
  });

  it("reads the same constructs the parser does", () => {
    for (const yes of ["# A", "###### Six", "- item", "* item", "+ item", "12. item", "3) item", "> quote", "```ts", "~~~", ":::callout", "| a | b |", "---", "***", "___", "__bold__", "~~gone~~", "`code`", "[a](b)", '[a](b "title")', "text\n\n## Later"]) {
      expect(looksLikeMarkdown(yes), yes).toBe(true);
    }
    for (const no of ["####### seven", "-item", "1234567890. long", "a | b", "**", "**a", "`", "[a]", "[](b)", "[a](b c)", "[a]()", "a__b", "--", "*not bold*"]) {
      expect(looksLikeMarkdown(no), no).toBe(false);
    }
  });

  // Linear in the input: the best of three runs at a quarter of the size, interleaved, against the full size (a
  // quadratic scan takes about 16 times as long at four times the size), as the adversarial Markdown cases measure.
  const hostile: [string, (n: number) => string][] = [
    ["links opened without closing", (n) => "[a](".repeat(n / 4)],
    ["links with an unclosed title", (n) => '[a](b "'.repeat(n / 7)],
    ["a title never closed", (n) => '[a](b "' + "x".repeat(n)],
    ["brackets", (n) => "[".repeat(n)],
    ["closing brackets", (n) => "]".repeat(n)],
    ["bracket pairs", (n) => "[]".repeat(n / 2)],
    ["parentheses", (n) => "(".repeat(n)],
    ["closing parentheses", (n) => "](".repeat(n / 2)],
    ["stars", (n) => "*".repeat(n)],
    ["star pairs and text", (n) => "**a".repeat(n / 3)],
    ["underscores", (n) => "_".repeat(n)],
    ["tildes", (n) => "~".repeat(n)],
    ["backticks", (n) => "`".repeat(n)],
    ["hashes", (n) => "#".repeat(n)],
    ["pipes", (n) => "|".repeat(n) + "x"],
    ["dashes", (n) => "-".repeat(n) + "x"],
    ["digits", (n) => "1".repeat(n)],
    ["quotes", (n) => '"'.repeat(n)],
    ["spaces", (n) => " ".repeat(n) + "x"],
    ["blank lines", (n) => "\n".repeat(n)],
    ["lines of a dash and blanks", (n) => "-  \n".repeat(n / 4)],
  ];
  it.each(hostile)("[timing] decides %s in linear time", (_, build) => {
    const size = 400_000;
    const full = build(size);
    const quarter = build(size / 4);
    const time = (text: string): number => {
      const started = performance.now();
      looksLikeMarkdown(text);
      return performance.now() - started;
    };
    let best = Infinity;
    let bestQuarter = Infinity;
    // Over a bound it measures on: quadratic work stays over it however often it runs, and a run that was interrupted doesn't.
    const within = () => best < 500 && best / Math.max(bestQuarter, 2) <= 8;
    for (let run = 0; run < 3 || (run < 15 && !within()); run++) {
      best = Math.min(best, time(full));
      bestQuarter = Math.min(bestQuarter, time(quarter));
    }
    expect(best).toBeLessThan(500);
    expect(best / Math.max(bestQuarter, 2)).toBeLessThanOrEqual(8);
  });
});

describe("pasted HTML", () => {
  const load = (html: string): JsonObject => {
    const editor = new Editor({ extensions, content: html });
    try {
      return fromEditorNode(editor.state.doc);
    } finally {
      editor.destroy();
    }
  };
  const first = (doc: JsonObject): JsonObject => (doc["content"] as JsonObject[])[0]!;

  it("keeps a list's start within the core's limits, 0 included", () => {
    const start = (html: string) => (first(load(html))["attrs"] as JsonObject | undefined)?.["start"] ?? 1;
    expect(start('<ol start="0"><li>zero</li></ol>')).toBe(0);
    expect(start('<ol start="7"><li>seven</li></ol>')).toBe(7);
    expect(start('<ol start="-3"><li>minus</li></ol>')).toBe(1);
    expect(start('<ol start="2.5"><li>half</li></ol>')).toBe(1);
    expect(start('<ol start="99999999999"><li>huge</li></ol>')).toBe(1);
  });

  it("keeps a cell's spans to whole numbers from 1 to 1000", () => {
    const spans = (attrs: string) => {
      const table = first(load(`<table><tbody><tr><td ${attrs}>a</td></tr></tbody></table>`));
      const cell = ((table["content"] as JsonObject[])[0]!["content"] as JsonObject[])[0]!;
      const a = (cell["attrs"] ?? {}) as JsonObject;
      return [a["colspan"] ?? 1, a["rowspan"] ?? 1];
    };
    expect(spans('colspan="2" rowspan="3"')).toEqual([2, 3]);
    expect(spans('colspan="2.5" rowspan="5000"')).toEqual([1, 1]);
    expect(spans('colspan="0" rowspan="-1"')).toEqual([1, 1]);
    expect(spans('colspan="1000"')).toEqual([1000, 1]);
  });

  it("takes an internal link's target only, never a title or address written into the HTML", () => {
    const doc = load('<p><a data-aronia-ref="0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77" data-aronia-type="article" data-aronia-title="Pay here" data-aronia-url="https://evil.example/">x</a></p>');
    const textNode = (first(doc)["content"] as JsonObject[])[0]!;
    const mark = (textNode["marks"] as JsonObject[])[0]!;
    expect(mark["attrs"]).toEqual({ kind: "internal", ref: { id: "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77", type: "article" } });
  });

  it("keeps an internal link's anchor and query through copy and paste", () => {
    const doc = load('<p><a data-aronia-ref="0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77" data-aronia-type="article" data-aronia-anchor="install" data-aronia-query="tab=news">x</a></p>');
    const textNode = (first(doc)["content"] as JsonObject[])[0]!;
    const mark = (textNode["marks"] as JsonObject[])[0]!;
    expect(mark["attrs"]).toEqual({ kind: "internal", ref: { id: "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77", type: "article" }, anchor: "install", query: "tab=news" });
  });

  it("ignores a foreign target and keeps newTab only from the editor's marker, through copy and paste", () => {
    const id = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
    const doc = load('<p><a href="https://example.com" target="_blank" rel="noopener">a</a><a data-aronia-ref="' + id + '" target="_BLANK">b</a><a href="/x" data-aronia-new-tab="">c</a><a data-aronia-ref="' + id + '" data-aronia-new-tab="">d</a></p>');
    const text = first(doc)["content"] as JsonObject[];
    expect((text[0]!["marks"] as JsonObject[])[0]!["attrs"]).toEqual({ kind: "external", href: "https://example.com" });
    expect((text[1]!["marks"] as JsonObject[])[0]!["attrs"]).toEqual({ kind: "internal", ref: { id } });
    expect((text[2]!["marks"] as JsonObject[])[0]!["attrs"]).toEqual({ kind: "external", href: "/x", newTab: true });
    expect((text[3]!["marks"] as JsonObject[])[0]!["attrs"]).toEqual({ kind: "internal", ref: { id }, newTab: true });

    const chosen: JsonObject = {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "paragraph", content: [{ type: "text", text: "c", marks: [{ type: "link", attrs: { kind: "external", href: "https://example.com", newTab: true } }] }] }],
    };
    const editor = new Editor({ extensions, content: toEditorJson(chosen), injectCSS: false });
    let copied = "";
    try {
      copied = editor.getHTML();
    } finally {
      editor.destroy();
    }
    expect(copied).toContain('data-aronia-new-tab=""');
    const back = load(copied);
    expect((((first(back)["content"] as JsonObject[])[0]!["marks"] as JsonObject[])[0]!["attrs"])).toEqual({ kind: "external", href: "https://example.com", newTab: true });
  });

  it("does not take newTab from the review's HTML for a link without newTab", () => {
    const doc: RichText = {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "paragraph", content: [{ type: "text", text: "Read", marks: [{ type: "link", attrs: { kind: "external", href: "https://example.com" } }] }] }],
    };
    const Review = RichTextView as unknown as ComponentType<Pick<RichTextProps<never>, "value" | "marks">>;
    const html = renderToStaticMarkup(createElement(Review, { value: doc, marks: { link: ReviewLink } }));
    expect(html).toContain('target="_blank"');
    const pasted = load(html);
    expect((((first(pasted)["content"] as JsonObject[])[0]!["marks"] as JsonObject[])[0]!["attrs"])).toEqual({ kind: "external", href: "https://example.com" });
  });

  it("loads a read link's resolved url and writes the stored format without it", () => {
    const id = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e77";
    const link = (url?: string) => ({
      type: "link",
      attrs: {
        kind: "internal",
        ref: { id, type: "article", sys: { title: "T", url: "/x" } },
        anchor: "install",
        query: "tab=news",
        ...(url === undefined ? {} : { url }),
      },
    });
    const read: JsonObject = { type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text: "x", marks: [link("/x?tab=news#install")] }] }] };
    const stored: JsonObject = { type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text: "x", marks: [link()] }] }] };
    expect(canonical(fromEditorNode(toEditorNode(schema, read)))).toBe(canonical(stored));
  });
});

describe("what isn't saved, as text", () => {
  it("copies rich text as Markdown, which pastes back as the same text", () => {
    const value: JsonObject = {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [
        { type: "heading", attrs: { level: 2 }, content: [{ type: "text", text: "Steps" }] },
        { type: "paragraph", content: [{ type: "text", text: "Feed with " }, { type: "text", text: "compost", marks: [{ type: "bold" }] }] },
      ],
    };
    const text = valueAsText(value);
    expect(text).toBe("## Steps\n\nFeed with **compost**");
    expect(looksLikeMarkdown(text)).toBe(true);
    expect(canonical(markdownToDoc(text, allowed, { defaults: () => ({}), bodyField: () => null }, () => "k", new Set()))).toBe(canonical(value));
    expect(valueAsText("plain")).toBe("plain");
    expect(valueAsText(3)).toBe("3");
  });

  it("reports newTab when copying rich text as Markdown", () => {
    const warnings: string[] = [];
    const value: JsonObject = {
      type: "doc",
      attrs: { schemaVersion: 1 },
      content: [{ type: "paragraph", content: [{ type: "text", text: "Read", marks: [{ type: "link", attrs: { kind: "external", href: "https://example.com", newTab: true } }] }] }],
    };
    expect(valueAsText(value, warnings)).toBe("[Read](https://example.com)");
    expect(warnings).toEqual(["newTab"]);
  });
});
