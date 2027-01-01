// The tokens (src/styles.css) hold together: the forced dark theme and prefers-color-scheme's are the same values, the
// host's pages (src/Aronia.Identity/Assets/pages.css) carry the admin's values, and the pairs the admin draws keep AA
// contrast in both themes (text 4.5:1; control edges and focus 3:1).
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { parseTokens, resolve, themes } from "../src/docs/tokens.js";
import { SITE_TINTS } from "../src/model/siteMark.js";

const read = (path: string) => readFileSync(fileURLToPath(new URL(path, import.meta.url)), "utf8");
const admin = parseTokens(read("../src/styles.css"));
const pages = parseTokens(read("../../../src/Aronia.Identity/Assets/pages.css"));

describe.each([
  ["styles.css", admin],
  ["pages.css", pages],
])("%s", (_, set) => {
  it("has light and dark tokens", () => {
    expect(set.light.length).toBeGreaterThan(20);
    expect(set.dark.size).toBeGreaterThan(20);
  });
  it("writes the same dark values for data-theme and prefers-color-scheme", () => {
    expect(Object.fromEntries(set.darkMedia)).toEqual(Object.fromEntries(set.dark));
  });
});

it("has a light and a dark tile for every site tint", () => {
  const { light, dark } = themes(admin);
  for (let i = 1; i <= SITE_TINTS; i++) {
    for (const name of [`site-${i}-soft`, `site-${i}-ink`]) {
      expect(light.has(name), name).toBe(true);
      expect(admin.dark.has(name), `dark ${name}`).toBe(true);
    }
    expect(dark.get(`site-${i}-soft`)).not.toBe(light.get(`site-${i}-soft`));
  }
});

it("gives the host's pages the admin's values", () => {
  const a = themes(admin);
  const p = themes(pages);
  for (const [theme, ours, theirs] of [
    ["light", a.light, p.light],
    ["dark", a.dark, p.dark],
  ] as const) {
    for (const [name, value] of theirs) expect(`${theme} --${name}: ${value}`).toBe(`${theme} --${name}: ${ours.get(name)}`);
  }
});

function luminance(hex: string): number {
  const channels = [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16) / 255).map((v) => (v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4));
  return 0.2126 * channels[0]! + 0.7152 * channels[1]! + 0.0722 * channels[2]!;
}

function contrast(a: string, b: string): number {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x) as [number, number];
  return (hi + 0.05) / (lo + 0.05);
}

const grounds = ["bg", "surface", "surface-2", "surface-3", "hover"];
const TEXT: [string, string][] = [
  ...["text", "text-2", "text-3", "accent"].flatMap((ink): [string, string][] => grounds.map((g) => [ink, g])),
  ["accent", "accent-soft"],
  ["accent-soft-text", "accent-soft"],
  ["on-accent", "accent-solid"],
  ["on-accent", "accent-solid-hover"],
  ["cs-ink", "cs-soft"],
  ["cs-ink", "surface"],
  ["on-cs", "cs"],
  ["agent-ink", "agent-soft"],
  ["agent-ink", "surface"],
  ["attn", "attn-soft"],
  ["attn", "surface"],
  ["attn", "bg"],
  ["success", "success-soft"],
  ["success", "surface"],
  ["danger", "danger-soft"],
  ["danger", "surface"],
  ["danger", "bg"],
  ["text", "info-soft"],
  ["text", "added"],
  ["text", "removed"],
  // The bar: its text, what is chosen on it, and where edits go in a changeset and in one that is closed.
  ["bar-ink", "bar"],
  ["bar-dim", "bar"],
  ["bar-ink", "bar-2"],
  ["bar-dim", "bar-2"],
  ["bar-cs-ink", "bar-cs-soft"],
  ["bar-attn-ink", "bar-attn-soft"],
  // Sites' letter tiles.
  ...Array.from({ length: SITE_TINTS }, (_, i): [string, string] => [`site-${i + 1}-ink`, `site-${i + 1}-soft`]),
];
const EDGES: [string, string][] = [
  ...["control-border", "focus"].flatMap((edge): [string, string][] => grounds.map((g) => [edge, g])),
  ["focus", "accent-soft"],
  ["bar-focus", "bar"],
  ["bar-line", "bar"],
  ["bar-cs", "bar"],
  ["bar-attn", "bar"],
  ["accent-solid", "surface"],
  ["cs", "surface"],
  ["cs", "bg"],
  ["agent", "agent-soft"],
  // Charts: a line and a bar on a panel, on the page and on the chosen row; a bar on its track.
  ...["chart-people", "chart-ai"].flatMap((line): [string, string][] => ["surface", "bg", "accent-soft", "surface-3"].map((g) => [line, g])),
];

describe.each(["light", "dark"] as const)("contrast in the %s theme", (theme) => {
  const values = themes(admin)[theme];
  const colour = (name: string) => resolve(values.get(name) ?? "", values);
  it.each([...TEXT.map(([a, b]) => [a, b, 4.5] as const), ...EDGES.map(([a, b]) => [a, b, 3] as const)])("%s on %s is at least %s:1", (a, b, min) => {
    expect(contrast(colour(a), colour(b))).toBeGreaterThanOrEqual(min);
  });
});
it("styles compare diffs safely: auto tables scroll in their own focusable box, current rows keep their colours, and fields pad their ring", () => {
  const css = read("../src/styles.css");
  const table = /\.rich-diff table,\s*\.diff-table \{([^}]*)\}/.exec(css)?.[1] ?? "";
  expect(table).toContain("table-layout: auto");
  expect(table).not.toContain("table-layout: fixed");
  expect(table).toContain("min-width: 100%");
  const cells = /\.rich-diff :where\(th, td\),\s*\.diff-table :where\(th, td\) \{([^}]*)\}/.exec(css)?.[1] ?? "";
  expect(cells).toContain("min-width: 9rem");
  expect(css).toContain(".diff-table-scroll:focus-visible");
  // The current table row is outlined, not filled, so the removed/added colours stay visible.
  const currentRow = /:is\(\.review-text, \.review-wording\) tr\[data-change-current\][^{]*\{([^}]*)\}/.exec(css)?.[1] ?? "";
  expect(currentRow).toContain("outline");
  expect(currentRow).not.toContain("background");
  expect(css).not.toContain("tr[data-change-current] > *");
  expect(css).not.toContain(".diff-table-row-removed");
  expect(css).not.toContain("--accent-soft-hover");
  // The text view gives every field the same padding, so the ring has room and nothing shifts when it moves.
  const padded = /:is\(\.review-text, \.review-wording\) \.field-diff \{([^}]*)\}/.exec(css)?.[1] ?? "";
  expect(padded).toContain("padding:");
  expect(css).toContain(".diff-mark-change");
  expect(css).toContain(".diff-change-note");
});

it("draws one focus ring around a rich text field's box, never on its text area, and only for the innermost field", () => {
  const css = read("../src/styles.css");
  // The text area draws no outline of its own: the box around it draws the border, outline and halo an input has.
  expect(css).toMatch(/\.rt-editor:focus,\s*\.rt-editor:focus-visible \{\s*outline: none;\s*\}/);
  expect(css).toMatch(/:where\(\.rt:not\(:has\(\.rt-component :focus\)\)\) > \.rt-box:focus-within \{[^}]*outline: 2px solid var\(--focus\);[^}]*box-shadow: 0 0 0 4px var\(--accent-soft\);/);
  // Focus on anything in a component (a plain field, its move button, another rich text) is not the outer field's, invalid or not.
  expect(css).toMatch(/:where\(\.rt\.rt-invalid:not\(:has\(\.rt-component :focus\)\)\) > \.rt-box:focus-within/);
  expect(css).not.toMatch(/:has\(\.rt :focus\)/);
  // A nested field in a write-mode text keeps the ordinary field's box, toolbar and editor.
  expect(css).toContain(".editor-form .rt-place > .rt-box > .rt-toolbar");
  expect(css).toContain(".editor-form .rt-place > .rt-box > .rt-content > .rt-editor");
  expect(css).toContain(".rt-place > .rt-hint");
  // A selected component's outline stays off while focus is in one of its own fields.
  expect(css).toContain(".rt-component-selected:not(:focus-within)");
  expect(css).toContain(".ProseMirror-selectednode > .rt-component:not(:focus-within)");
});

it("paints the preview's backdrop with the theme's canvas, so a reload doesn't flash white in dark mode", () => {
  const css = read("../src/styles.css");
  for (const selector of [".preview-viewport", ".preview-frame"]) {
    const body = new RegExp(`^\\${selector} \\{([^}]*)\\}$`, "m").exec(css)?.[1];
    expect(body, selector).toBeDefined();
    expect(body, selector).toContain("background: var(--canvas)");
  }
});

it("keeps a link's address in its own direction, whatever the link's text holds", () => {
  const css = read("../src/styles.css");
  expect(css).toMatch(/\.link-note \{\s*unicode-bidi: isolate;\s*direction: ltr;/);
  expect(css).toMatch(/\.review-link,\s*\.internal-link \{\s*unicode-bidi: isolate;/);
});

it("keeps the panel foot on one line at 320 px unless it has a fifth link", () => {
  const css = read("../src/styles.css");
  expect(css).toMatch(
    /@media \(max-width: 367px\) \{\s*\.panel-nav-foot \.nav-list \{\s*flex-wrap: nowrap;\s*justify-content: space-between;\s*\}\s*\.panel-nav-foot \.nav-list:has\(> :nth-child\(5\)\) \{\s*flex-wrap: wrap;\s*justify-content: flex-start;\s*\}/,
  );
});
