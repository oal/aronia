// A value from outside is taken in as steps over what differs (takeIn.ts), whatever the two texts are.
import fc from "fast-check";
import { Editor } from "@tiptap/core";
import type { Node as PMNode } from "@tiptap/pm/model";
import { TextSelection } from "@tiptap/pm/state";
import { expect, it } from "vitest";
import { allowedOf, richTextExtensions } from "../src/editor/richtext/schema.js";
import { takeIn } from "../src/editor/richtext/takeIn.js";

// On an element: an editor without one has no plugins.
const editor = new Editor({ element: document.createElement("div"), injectCSS: false, extensions: richTextExtensions({ allowed: allowedOf(null, ["quote"]), componentView: null, placeholder: () => "", extra: [] }) });
const { schema } = editor;

const inline = fc.array(fc.tuple(fc.stringMatching(/^[ab 😀]{1,4}$/u), fc.boolean()), { maxLength: 3 }).map((runs) => runs.map(([text, bold]) => ({ type: "text", text, ...(bold ? { marks: [{ type: "bold" }] } : {}) })));
const paragraph = inline.map((content) => ({ type: "paragraph", content }));
const item = fc.array(paragraph, { minLength: 1, maxLength: 2 }).map((content) => ({ type: "listItem", content }));
const block = fc.oneof(
  { weight: 4, arbitrary: paragraph },
  inline.map((content) => ({ type: "heading", attrs: { level: 2 }, content })),
  fc.tuple(fc.constantFrom("bulletList", "orderedList"), fc.array(item, { minLength: 1, maxLength: 3 })).map(([type, content]) => ({ type, content })),
  fc.array(paragraph, { minLength: 1, maxLength: 2 }).map((content) => ({ type: "blockquote", content })),
  fc.constantFrom("One", "Two").map((text) => ({ type: "component", attrs: { key: "q1", componentType: "quote", fields: { text } } })),
);
const text = fc.array(block, { minLength: 1, maxLength: 5 }).map((content) => schema.nodeFromJSON({ type: "doc", content }));

it("gives the text that came, and keeps every place outside what differs", () => {
  fc.assert(
    fc.property(text, text, (before, after) => {
      const state = editor.state.apply(editor.state.tr.replaceWith(0, editor.state.doc.content.size, before.content));
      const tr = takeIn(state, after);
      if (tr === null) return state.doc.content.eq(after.content);
      expect(tr.doc.content.toJSON()).toEqual(after.content.toJSON());
      tr.doc.check();
      // Of blocks that are alike any may be the one that goes, so places in the first block that differs may move.
      const $start = before.resolve(before.content.findDiffStart(after.content)!);
      const start = $start.depth === 0 ? $start.pos : $start.before(1);
      for (let at = 0; at <= start; at++) expect(tr.mapping.map(at, -1)).toBe(at);
      return true;
    }),
    { numRuns: 1000 },
  );
});

it("shows an empty heading that came as it is, with the whole text selected", () => {
  editor.commands.setContent({ type: "doc", content: [{ type: "paragraph", content: [{ type: "text", text: "A note." }] }] });
  editor.commands.setTextSelection({ from: 1, to: 8 });
  editor.view.dispatch(takeIn(editor.state, schema.nodeFromJSON({ type: "doc", content: [{ type: "heading", attrs: { level: 2 } }] }))!);
  expect(editor.state.doc.firstChild!.type.name).toBe("heading");
});

it("keeps the caret in its own words when paragraphs on both sides of it change", () => {
  const p = (text: string) => ({ type: "paragraph", content: [{ type: "text", text }] });
  const doc = (...content: object[]) => schema.nodeFromJSON({ type: "doc", content });
  const list = (...texts: string[]) => ({ type: "bulletList", content: texts.map((text) => ({ type: "listItem", content: [p(text)] })) });
  const caretIn = (before: PMNode, after: PMNode) => {
    let at = 0;
    before.descendants((node, pos) => {
      if (node.isText && node.text === "My words") at = pos + 3;
    });
    const filled = editor.state.apply(editor.state.tr.replaceWith(0, editor.state.doc.content.size, before.content));
    const state = filled.apply(filled.tr.setSelection(TextSelection.create(filled.doc, at)));
    const next = state.apply(takeIn(state, after)!);
    expect(next.doc.content.toJSON()).toEqual(after.content.toJSON());
    const { parent, parentOffset } = next.selection.$from;
    return [parent.textContent, parentOffset];
  };
  expect(caretIn(doc(p("One"), p("My words"), p("Three")), doc(p("One, theirs"), p("My words"), p("Three, theirs")))).toEqual(["My words", 3]);
  expect(caretIn(doc(p("One"), p("My words"), p("Three")), doc(p("New"), p("One, theirs"), p("My words"), p("Four"), p("Five")))).toEqual(["My words", 3]);
  expect(caretIn(doc(list("One", "My words", "Three")), doc(list("One, theirs", "My words", "Three, theirs")))).toEqual(["My words", 3]);
});

const p = (text: string) => ({ type: "paragraph", ...(text ? { content: [{ type: "text", text }] } : {}) });
const h = (text: string) => ({ ...p(text), type: "heading", attrs: { level: 2 } });
const list = (...texts: string[]) => ({ type: "bulletList", content: texts.map((text) => ({ type: "listItem", content: [p(text)] })) });
const blocksOf = (node: PMNode) => {
  const out: string[] = [];
  node.descendants((n) => void (n.isTextblock && out.push(n.textContent)));
  return out;
};

it.each<[string, object[], object[], string[]]>([
  ["moved down", [p("One"), p("My words"), p("Three"), p("Four")], [p("One"), p("Three"), p("My words"), p("Four")], ["One", "Three", "My words!", "Four"]],
  ["moved to the end", [p("My words"), p("Two"), p("Three")], [p("Two"), p("Three"), p("My words")], ["Two", "Three", "My words!"]],
  ["made a heading", [p("One"), p("My words"), p("Three")], [p("One"), h("My words"), p("Three")], ["One", "My words!", "Three"]],
  ["made a heading and written on", [p("One"), p("My words"), p("Three")], [p("One"), h("My words, more"), p("Three, theirs")], ["One", "My words!, more", "Three, theirs"]],
  ["made an item of a list", [p("One"), p("My words"), p("Three")], [p("One"), list("My words"), p("Three")], ["One", "My words!", "Three"]],
  ["taken out", [p("One"), p("My words"), p("Three")], [p("One"), p("Three")], ["One", "!", "Three"]],
  ["taken out, with its neighbours changed", [p("One"), p("My words"), p("Three")], [p("One, theirs"), p("Three, theirs")], ["One, theirs", "!", "Three, theirs"]],
  ["taken out at the end", [p("One"), p("My words")], [p("One")], ["One", "!"]],
  ["taken out of a list", [list("One", "My words", "Three")], [list("One", "Three")], ["One", "!", "Three"]],
  ["taken out beside one much like it", [p("Your words"), p("My words"), p("Other words")], [p("Your words"), p("Other words")], ["Your words", "!", "Other words"]],
  ["replaced by another text", [p("One"), p("My words"), p("Three")], [p("One"), p("Something else"), p("Three")], ["One", "!", "Something else", "Three"]],
])("has the next words with the paragraph the caret is in, or beside where it was: %s", (_, before, after, expected) => {
  const doc = (content: object[]) => schema.nodeFromJSON({ type: "doc", content });
  let state = editor.state.apply(editor.state.tr.replaceWith(0, editor.state.doc.content.size, doc(before).content));
  let at = 0;
  state.doc.descendants((node, pos) => void (node.isText && node.text === "My words" && (at = pos + node.nodeSize)));
  state = state.apply(state.tr.setSelection(TextSelection.create(state.doc, at)));
  state = state.apply(takeIn(state, doc(after), true)!);
  state = state.apply(state.tr.insertText("!"));
  state.doc.check();
  expect(blocksOf(state.doc)).toEqual(expected);
});

it("puts nothing in where nobody is writing", () => {
  const doc = (...content: object[]) => schema.nodeFromJSON({ type: "doc", content });
  const state = editor.state.apply(editor.state.tr.replaceWith(0, editor.state.doc.content.size, doc(p("One"), p("Two")).content));
  expect(blocksOf(takeIn(state.apply(state.tr.setSelection(TextSelection.create(state.doc, 2))), doc(p("Two")))!.doc)).toEqual(["Two"]);
});
