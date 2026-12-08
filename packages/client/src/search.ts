import type { SearchSnippet } from "./types.js";

/**
 * A snippet as runs of text, each marked when it is a match: render them as text (`<mark>` the matches), never as
 * HTML, since the text is the content as written.
 */
export function snippetParts(snippet: SearchSnippet): { text: string; match: boolean }[] {
  const parts: { text: string; match: boolean }[] = [];
  let at = 0;
  for (const { start, end } of snippet.matches) {
    if (start < at || end <= start || end > snippet.text.length) continue;
    if (start > at) parts.push({ text: snippet.text.slice(at, start), match: false });
    parts.push({ text: snippet.text.slice(start, end), match: true });
    at = end;
  }
  if (at < snippet.text.length) parts.push({ text: snippet.text.slice(at), match: false });
  return parts;
}
