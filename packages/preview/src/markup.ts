// Marks left in a rendered page's text only (docs/spec/07-frontend.md#stega): a mark in the head, an attribute or a
// script is of no use to the overlay, and in a class name, a URL or a JSON block it breaks something. Written twice, on
// purpose: here and as Aronia.Razor's `Markup.WithMarksInTextOnly`; both run tests/fixtures/stega/markup.json. One pass
// over the page: a tag's quoted values may hold a `>`, and a script's or a style's text is never read as markup.

import { MARKED_ATTRIBUTES } from "./marks.js";
import { hasStega, stegaClean } from "./stega.js";

export interface MarkupOptions {
  /**
   * Elements kept whole, their attributes and everything they hold, as rendered: ones a framework hydrates from (Astro's
   * `astro-island`, whose props would otherwise lose their marks or no longer match what the server rendered).
   */
  keep?: readonly string[];
}

const RAW_TEXT = new Set(["script", "style", "title", "textarea"]);
const OVERLAY = new Set<string>(MARKED_ATTRIBUTES);

const isLetter = (c: string | undefined): boolean => c !== undefined && ((c >= "a" && c <= "z") || (c >= "A" && c <= "Z"));
const isNameChar = (c: string | undefined): boolean => isLetter(c) || (c !== undefined && ((c >= "0" && c <= "9") || c === "-"));
const isSpace = (c: string | undefined): boolean => c === " " || c === "\t" || c === "\n" || c === "\r" || c === "\f";

/**
 * A rendered page (or a fragment of one) with stega marks left only in its text and in the attributes the overlay reads
 * (`alt`, `title`, `aria-label`): the head, every other attribute, comments, scripts, styles, titles and text areas lose
 * theirs. A page without marks comes back as it is.
 */
export function withMarksInTextOnly(html: string, options: MarkupOptions = {}): string {
  if (!hasStega(html)) return html;
  const keep = new Set((options.keep ?? []).map((n) => n.toLowerCase()));
  let out = "";
  let at = 0;
  // Inside an element kept whole: how many of them are open.
  let kept = 0;
  // In the head nothing keeps a mark, not even an attribute the overlay reads (a feed link's title).
  let head = false;
  const clean = (text: string): string => (kept > 0 ? text : stegaClean(text));
  const cleaned = (end: number): number => {
    out += clean(html.slice(at, end));
    return end;
  };
  const skipSpace = (i: number): number => {
    while (i < html.length && isSpace(html[i])) i++;
    return i;
  };

  // A start tag's attributes, from after its name to after its ">": the values of the ones the overlay reads as they
  // are, the rest cleaned.
  const startTag = (i: number): number => {
    let from = at;
    while (i < html.length && html[i] !== ">") {
      if (isSpace(html[i]) || html[i] === "/") {
        i++;
        continue;
      }
      const nameStart = i++;
      while (i < html.length && !isSpace(html[i]) && html[i] !== "=" && html[i] !== ">" && html[i] !== "/") i++;
      const attribute = html.slice(nameStart, i).toLowerCase();
      let j = skipSpace(i);
      if (j >= html.length || html[j] !== "=") continue;
      j = skipSpace(j + 1);
      let valueStart: number;
      let valueEnd: number;
      if (html[j] === '"' || html[j] === "'") {
        valueStart = j + 1;
        const q = html.indexOf(html[j]!, valueStart);
        valueEnd = q >= 0 ? q : html.length;
        i = Math.min(valueEnd + 1, html.length);
      } else {
        valueStart = valueEnd = j;
        while (valueEnd < html.length && !isSpace(html[valueEnd]) && html[valueEnd] !== ">") valueEnd++;
        i = valueEnd;
      }
      if (!head && OVERLAY.has(attribute)) {
        out += clean(html.slice(from, valueStart)) + html.slice(valueStart, valueEnd);
        from = valueEnd;
      }
    }
    const end = Math.min(i + 1, html.length);
    out += clean(html.slice(from, end));
    return end;
  };

  while (at < html.length) {
    const open = html.indexOf("<", at);
    if (open < 0) return out + html.slice(at);
    out += html.slice(at, open);
    at = open;
    if (html.startsWith("<!--", at)) {
      const end = html.indexOf("-->", at + 4);
      at = cleaned(end >= 0 ? end + 3 : html.length);
      continue;
    }
    const next = html[at + 1];
    if (!(isLetter(next) || next === "/" || next === "!" || next === "?")) {
      // A "<" in text that markup of the app's own left as it is.
      out += html[at++];
      continue;
    }
    if (!isLetter(next)) {
      let nameEnd = at + 2;
      while (nameEnd < html.length && isNameChar(html[nameEnd])) nameEnd++;
      const closing = next === "/" ? html.slice(at + 2, nameEnd).toLowerCase() : "";
      const closes = keep.has(closing);
      if (closing === "head") head = false;
      at = cleaned(tagEnd(html, at));
      if (closes && kept > 0) kept--;
      continue;
    }
    let nameEnd = at + 1;
    while (nameEnd < html.length && isNameChar(html[nameEnd])) nameEnd++;
    const name = html.slice(at + 1, nameEnd).toLowerCase();
    head = name === "head" || (head && name !== "body");
    if (keep.has(name)) kept++;
    at = startTag(nameEnd);
    if (RAW_TEXT.has(name)) {
      at = cleaned(closingTag(html, name, at));
    }
  }
  return out;
}

/** Where a raw-text element's closing tag starts (its name in any case), or the end. */
function closingTag(html: string, name: string, from: number): number {
  for (let at = html.indexOf("</", from); at >= 0; at = html.indexOf("</", at + 2)) {
    if (html.slice(at + 2, at + 2 + name.length).toLowerCase() === name) return at;
  }
  return html.length;
}

/** The index after a tag's `>`, which its quoted attribute values may hold too. */
function tagEnd(html: string, at: number): number {
  let quote = "";
  for (; at < html.length; at++) {
    const c = html[at];
    if (quote !== "") quote = c === quote ? "" : quote;
    else if (c === '"' || c === "'") quote = c;
    else if (c === ">") return at + 1;
  }
  return html.length;
}
