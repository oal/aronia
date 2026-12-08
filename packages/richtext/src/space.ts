// The one whitespace class Markdown parsing uses, here and in the domain core (Aronia.Content.Markdown.IsSpace).

/**
 * Whitespace, the same as the server's (Aronia.Content.Markdown.IsSpace): tab to carriage return, space, U+0085,
 * Unicode space separators and the line and paragraph separators, not U+FEFF (which JavaScript's `\s` and `trim`
 * include).
 */
export function isMarkdownSpace(ch: string): boolean {
  const c = ch.charCodeAt(0);
  return (
    (c >= 0x09 && c <= 0x0d) || c === 0x20 || c === 0x85 || c === 0xa0 || c === 0x1680 || (c >= 0x2000 && c <= 0x200a) ||
    c === 0x2028 || c === 0x2029 || c === 0x202f || c === 0x205f || c === 0x3000
  );
}

/** The same whitespace as a regular-expression character class body. */
export const SPACE_CLASS = "\\t-\\r \\u0085\\u00a0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000";

