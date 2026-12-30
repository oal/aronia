// Lists as Word and Google Docs put them on the clipboard, made into the nested `ul` and `ol` the editor's schema reads:
// - Word on a computer writes each item as a paragraph with `mso-list:l0 level2 lfo1` in its style and its bullet or
//   number as text, inside `mso-list:Ignore`.
// - Word on the web writes a list of its own for each item, with the item's depth in `data-aria-level`.
// - Google Docs writes a nested list beside the item it belongs to, not in it.
// Styles are read under the name `withStylesRenamed` gave them. HTML without any of these is left as it is.
import { pastedStyle } from "./convert.js";

/** An item on its way into a list: its depth (from 1), whether it is numbered and by what, and its paragraphs. */
interface Item {
  level: number;
  ordered: boolean;
  /** The number it shows; null for a bullet, or a number in letters. */
  number: number | null;
  blocks: Element[];
}

const WORD = /mso-list\s*:/i;
const WORD_WEB = /data-aria-level\s*=/i;
const NESTED_BESIDE = /<\/li\s*>\s*<[uo]l[\s>]/i;
const HEADING = /^H[1-6]$/;

export function withPastedLists(html: string): string {
  // The editor's own copy is right already.
  if (/data-pm-slice/i.test(html) || !(WORD.test(html) || WORD_WEB.test(html) || NESTED_BESIDE.test(html))) return html;
  const { body } = new DOMParser().parseFromString(html, "text/html");
  if (WORD.test(html)) fromWord(body);
  if (WORD_WEB.test(html)) fromWordOnTheWeb(body);
  for (const list of body.querySelectorAll("ul > ul, ul > ol, ol > ul, ol > ol")) {
    const before = list.previousElementSibling;
    if (before?.tagName === "LI") before.append(list);
  }
  return body.innerHTML;
}

function fromWord(body: HTMLElement) {
  const listed = (el: Element) => /\blevel(\d+)/.exec(pastedStyle(el as HTMLElement, "mso-list"));
  const seen = new Set<Element>();
  for (const el of [...body.querySelectorAll("p, h1, h2, h3, h4, h5, h6, div")]) {
    if (seen.has(el) || !listed(el)) continue;
    // A numbered heading is a heading: only its number goes.
    if (HEADING.test(el.tagName)) {
      takeMarker(el);
      continue;
    }
    const items: Item[] = [];
    const taken: Element[] = [];
    for (let at: Element | null = el; at !== null; at = nextBlock(at)) {
      const level = HEADING.test(at.tagName) ? null : listed(at);
      const last = items.at(-1);
      if (level) {
        const marker = takeMarker(at);
        items.push({ level: Number(level[1]), ...marker, blocks: [at] });
      } else if (last && /\bMsoListParagraph/.test(at.className)) {
        // A further paragraph of the item above: Word gives it the list's style and no marker.
        last.blocks.push(at);
      } else break;
      seen.add(at);
      taken.push(at);
    }
    const place = body.ownerDocument.createComment("");
    el.before(place);
    for (const block of taken) block.remove();
    place.replaceWith(...listsOf(items, body.ownerDocument));
  }
}

/** The block after this one, or null where text of its own stands between them. */
function nextBlock(el: Element): Element | null {
  for (let at = el.nextSibling; at !== null; at = at.nextSibling) {
    if (at.nodeType === Node.ELEMENT_NODE) return at as Element;
    if (at.nodeType === Node.TEXT_NODE && (at.textContent ?? "").trim() !== "") return null;
  }
  return null;
}

/** Takes the bullet or number Word wrote as text out of a paragraph, and says which it was. */
function takeMarker(el: Element): { ordered: boolean; number: number | null } {
  const marker = [...el.querySelectorAll<HTMLElement>("*")].find((e) => pastedStyle(e, "mso-list") === "ignore");
  const words = (marker?.textContent ?? "").replace(/[\s\u00a0]+/g, "");
  marker?.remove();
  // "1.", "2)", "(a)", "iv." and "1.2.3"; a round bullet is the letter o, with nothing after it.
  const ordered = /^\(?(?:\d+(?:\.\d+)*[.)]?|[a-zæøå]{1,5}[.)])$/i.test(words);
  const digits = /(\d+)[.)]?$/.exec(words);
  return { ordered, number: ordered && digits ? Number(digits[1]) : null };
}

/** Word on the web: an item's own list, in a wrapper of its own. */
function fromWordOnTheWeb(body: HTMLElement) {
  for (const wrapper of body.querySelectorAll(".ListContainerWrapper")) wrapper.replaceWith(...wrapper.childNodes);
  // Each paragraph ends in a space that isn't the writer's.
  for (const end of body.querySelectorAll(".EOP")) if ((end.textContent ?? "").trim() === "") end.remove();
  const isList = (el: Element | null): el is Element => el !== null && /^[UO]L$/.test(el.tagName) && el.children.length > 0 && [...el.children].every((li) => li.tagName === "LI" && li.hasAttribute("data-aria-level"));
  const seen = new Set<Element>();
  for (const list of [...body.querySelectorAll("ul, ol")]) {
    if (seen.has(list) || !isList(list)) continue;
    const run: Element[] = [];
    for (let at: Element | null = list; isList(at); at = nextBlock(at)) {
      run.push(at);
      seen.add(at);
    }
    const items = run.flatMap((l) =>
      [...l.children].map((li, i): Item => {
        const start = Number(l.getAttribute("start") ?? 1);
        return { level: Number(li.getAttribute("data-aria-level")) || 1, ordered: l.tagName === "OL", number: l.tagName === "OL" ? start + i : null, blocks: [li] };
      }),
    );
    const place = body.ownerDocument.createComment("");
    list.before(place);
    for (const l of run) l.remove();
    place.replaceWith(...listsOf(items, body.ownerDocument));
  }
}

/** Items in reading order as nested lists: more than one where bullets turn to numbers, or the numbers begin again. */
function listsOf(items: readonly Item[], document: Document): Element[] {
  const lists: Element[] = [];
  const open: { list: Element; level: number; number: number | null }[] = [];
  for (const item of items) {
    // Out to the item's own level; the outermost list takes what is further out than itself.
    while (open.length > 1 && open.at(-1)!.level > item.level) open.pop();
    let at = open.at(-1);
    const inner = at !== undefined && item.level > at.level;
    const again = at !== undefined && !inner && item.ordered && item.number === 1 && at.number !== null;
    if (at === undefined || inner || again || (at.list.tagName === "OL") !== item.ordered) {
      const list = document.createElement(item.ordered ? "ol" : "ul");
      if (item.number !== null && item.number > 1) list.setAttribute("start", String(item.number));
      if (!inner) open.pop();
      const parent = open.at(-1)?.list.lastElementChild;
      if (parent) parent.append(list);
      else lists.push(list);
      at = { list, level: item.level, number: null };
      open.push(at);
    }
    at.level = Math.min(at.level, item.level);
    at.number = item.number;
    const li = document.createElement("li");
    for (const block of item.blocks) {
      if (block.tagName === "LI") li.append(...block.childNodes);
      else {
        const p = document.createElement("p");
        p.append(...block.childNodes);
        li.append(p);
      }
    }
    at.list.append(li);
  }
  return lists;
}
