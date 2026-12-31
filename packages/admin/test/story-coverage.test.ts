// Every component in src has stories (13, Look and layout: Storybook). A `.tsx` file that exports a component (a
// capitalised function or const) must be imported by a `*.stories.tsx` in its own folder: its own `X.stories.tsx`, or a
// sibling that shows it with others (`dialogs.stories.tsx` for the editor's dialogs, `Badge.stories.tsx` and the rest for
// `ui.tsx`'s exports). A stories file that shows a sibling's components through another piece (the field editors through
// testing/editorStory.tsx's scratch form) names it in a comment: `// Covers: fields.tsx, Form.tsx`. The few that don't
// make sense alone are listed below, each with why.
import { readdirSync, readFileSync, statSync } from "node:fs";
import { basename, dirname, join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import { expect, it } from "vitest";

const src = join(dirname(fileURLToPath(import.meta.url)), "..", "src");

/** Files whose components have no stories of their own, and why. */
const allowed: { [file: string]: string } = {
  "app.tsx": "the providers every story already sits in (.storybook/preview.tsx)",
  "main.tsx": "the entry point",
  "router.tsx": "the routes, which wrap the pages the page stories show",
  "i18n/i18n.tsx": "the language provider every story sits in",
  "docs/TokenDocs.tsx": "the MDX token pages' own pieces (src/docs/Tokens.mdx)",
  "editor/useFormValue.tsx": "a hook",
  "live/LiveProvider.tsx": "the live stream every page sits in: nothing of its own to see",
  "editor/richtext/lazy.tsx": "the lazy wrapper around RichTextEditor (RichText.stories.tsx)",
  "editor/richtext/RichTextEditor.tsx": "loaded through richtext/lazy.tsx; RichText.stories.tsx shows it",
  "editor/richtext/icons.tsx": "the toolbar's glyphs, shown by the Toolbar in RichText.stories.tsx",
  "editor/preview/layout.tsx": "the preview's sizing context, shown by PreviewPane.stories.tsx",
};

function files(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const path = join(dir, name);
    return statSync(path).isDirectory() ? files(path) : [path];
  });
}

const all = files(src);
const stories = all.filter((f) => f.endsWith(".stories.tsx"));
const components = all.filter((f) => f.endsWith(".tsx") && !f.endsWith(".stories.tsx") && /^export (?:function|const) [A-Z]/m.test(readFileSync(f, "utf8")));

/** Whether a stories file in the component's folder imports it. */
function covered(file: string): boolean {
  const name = basename(file, ".tsx");
  const pattern = new RegExp(`from "\\./${name.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}\\.js"`);
  return stories.some((s) => {
    if (dirname(s) !== dirname(file)) return false;
    const text = readFileSync(s, "utf8");
    const named = [...text.matchAll(/^\/\/ Covers: (.+)$/gm)].flatMap((m) => (m[1] ?? "").split(/,\s*/).map((n) => n.replace(/ .*$/, "")));
    return pattern.test(text) || named.includes(`${name}.tsx`);
  });
}

it("finds the components", () => {
  expect(components.length).toBeGreaterThan(40);
});

it("gives every component stories beside it", () => {
  const missing = components.map((f) => relative(src, f)).filter((f) => !(f in allowed) && !covered(join(src, f)));
  expect(missing).toEqual([]);
});

it("keeps the allow-list to files that exist and still lack stories", () => {
  const stale = Object.keys(allowed).filter((f) => !all.includes(join(src, f)) || (components.includes(join(src, f)) && covered(join(src, f))));
  expect(stale).toEqual([]);
});
