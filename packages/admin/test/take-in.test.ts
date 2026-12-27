// A value from outside is taken in as one step over what differs (takeIn.ts), whatever the two texts are.
import fc from "fast-check";
import { Editor } from "@tiptap/core";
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

it("gives the text that came, in one step, and keeps every place outside what differs", () => {
  fc.assert(
    fc.property(text, text, (before, after) => {
      const state = editor.state.apply(editor.state.tr.replaceWith(0, editor.state.doc.content.size, before.content));
      const tr = takeIn(state, after);
      if (tr === null) return state.doc.content.eq(after.content);
      expect(tr.steps).toHaveLength(1);
      expect(tr.doc.content.toJSON()).toEqual(after.content.toJSON());
      tr.doc.check();
      const start = before.content.findDiffStart(after.content)!;
      for (let at = 0; at < start; at++) expect(tr.mapping.map(at)).toBe(at);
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
