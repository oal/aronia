// Reads the token blocks out of a stylesheet (the admin's styles.css, the host's pages.css): the light values on :root,
// the dark ones under :root[data-theme="dark"] and again under the prefers-color-scheme query. The token pages in
// Storybook show what this finds, and test/tokens.test.ts keeps the dark blocks equal and pages.css in step.

export interface TokenSet {
  /** Custom properties on `:root`, in order, with the group their preceding comment names. */
  light: Token[];
  /** Custom properties under `:root[data-theme="dark"]`. */
  dark: Map<string, string>;
  /** Custom properties under `@media (prefers-color-scheme: dark) { :root:not([data-theme="light"]) }`. */
  darkMedia: Map<string, string>;
}

export interface Token {
  name: string;
  value: string;
  group: string;
}

function blockAfter(css: string, opener: string): string | null {
  const at = css.indexOf(opener);
  if (at < 0) return null;
  let depth = 0;
  const start = css.indexOf("{", at);
  for (let i = start; i < css.length; i++) {
    if (css[i] === "{") depth++;
    else if (css[i] === "}" && --depth === 0) return css.slice(start + 1, i);
  }
  return null;
}

function declarations(block: string | null): Map<string, string> {
  const out = new Map<string, string>();
  if (block === null) return out;
  for (const match of block.replace(/\/\*[\s\S]*?\*\//g, "").matchAll(/--([a-z0-9-]+)\s*:\s*([^;]+);/g)) out.set(match[1]!, match[2]!.trim().replace(/\s+/g, " "));
  return out;
}

export function parseTokens(css: string): TokenSet {
  const light: Token[] = [];
  const root = blockAfter(css, ":root {") ?? "";
  let group = "";
  const statements = root.matchAll(/\/\*\s*([\s\S]*?)\s*\*\/|--([a-z0-9-]+)\s*:\s*([^;]+);/g);
  for (const m of statements) {
    if (m[1] !== undefined) group = m[1].replace(/\s+/g, " ");
    else light.push({ name: m[2]!, value: m[3]!.trim().replace(/\s+/g, " "), group });
  }
  const media = blockAfter(css, "@media (prefers-color-scheme: dark)");
  return {
    light,
    dark: declarations(blockAfter(css, ':root[data-theme="dark"] {')),
    darkMedia: declarations(media === null ? null : blockAfter(media, ':root:not([data-theme="light"]) {')),
  };
}

/** A token's value with `var(--x)` references to the same theme's tokens resolved. */
export function resolve(value: string, theme: Map<string, string>): string {
  return value.replace(/var\(--([a-z0-9-]+)\)/g, (whole, name: string) => {
    const found = theme.get(name);
    return found === undefined ? whole : resolve(found, theme);
  });
}

/** The light and the dark theme as maps (dark: the light values with the dark block's on top). */
export function themes(set: TokenSet): { light: Map<string, string>; dark: Map<string, string> } {
  const light = new Map(set.light.map((t) => [t.name, t.value]));
  return { light, dark: new Map([...light, ...set.dark]) };
}
