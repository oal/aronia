// Lists pasted from Word (on a computer and on the web) and from Google Docs, in the shapes they put on the clipboard.
import { describe, expect, it } from "vitest";
import { withStylesRenamed } from "../src/editor/richtext/convert.js";
import { withPastedLists } from "../src/editor/richtext/pastedLists.js";

/** The lists as an outline: a marker, the words, and what is inside. */
function outline(html: string): string[] {
  const { body } = new DOMParser().parseFromString(withPastedLists(withStylesRenamed(html)), "text/html");
  const lines: string[] = [];
  const own = (li: Element) => [...li.childNodes].filter((n) => !/^[UO]L$/.test(n.nodeName)).map((n) => (n.textContent ?? "").replace(/\s+/g, " ").trim()).filter(Boolean).join(" / ");
  const walk = (el: Element, depth: number) => {
    for (const child of el.children) {
      if (/^[UO]L$/.test(child.tagName)) {
        const start = Number(child.getAttribute("start") ?? 1);
        [...child.children].forEach((li, i) => {
          expect(li.tagName).toBe("LI");
          lines.push(`${"  ".repeat(depth)}${child.tagName === "OL" ? `${start + i}.` : "-"} ${own(li)}`);
          walk(li, depth + 1);
        });
      } else if (depth === 0 && child.tagName !== "B" && child.querySelector("ul, ol") === null) lines.push(`${child.tagName.toLowerCase()}: ${(child.textContent ?? "").replace(/\s+/g, " ").trim()}`);
      else walk(child, depth);
    }
  };
  walk(body, 0);
  return lines;
}

const nbsp = "&nbsp;".repeat(6);
/** A paragraph as Word on a computer writes a list's item. */
const word = (marker: string, text: string, { level = 1, list = 0, place = "Middle" } = {}) =>
  `<p class=MsoListParagraphCxSp${place} style='margin-left:${36 * level}.0pt;mso-add-space:auto;text-indent:-18.0pt;mso-list:l${list} level${level} lfo${list + 1}'><![if !supportLists]><span lang=EN-GB style='font-family:Symbol;mso-fareast-font-family:Symbol'><span style='mso-list:Ignore'>${marker}<span style='font:7.0pt "Times New Roman"'>${nbsp} </span></span></span><![endif]><span lang=EN-GB>${text}<o:p></o:p></span></p>\n\n`;

describe("lists pasted from Word on a computer", () => {
  it("makes bullets a list, with the paragraphs around it", () => {
    const html = `<html><head><style>@list l0 {mso-list-id:1;}</style></head><body lang=EN-GB><!--StartFragment--><p class=MsoNormal>Before<o:p></o:p></p>\n${word("·", "Kindling", { place: "First" })}${word("·", "A <b>torch</b>", { place: "Last" })}<p class=MsoNormal>After<o:p></o:p></p><!--EndFragment--></body></html>`;
    expect(outline(html)).toEqual(["p: Before", "- Kindling", "- A torch", "p: After"]);
    expect(withPastedLists(withStylesRenamed(html))).toContain("<b>torch</b>");
  });

  it("nests by level, bullets and numbers in each other", () => {
    const html = word("1.", "First") + word("a.", "Under the first", { level: 2 }) + word("i.", "Deeper", { level: 3 }) + word("2.", "Second") + word("o", "A round bullet", { level: 2 }) + word("§", "A square one", { level: 3 }) + word("3.", "Third");
    expect(outline(html)).toEqual(["1. First", "  1. Under the first", "    1. Deeper", "2. Second", "  - A round bullet", "    - A square one", "3. Third"]);
  });

  it("begins a list again where Word's numbers do, and keeps the number a list goes on from", () => {
    expect(outline(word("1.", "One") + word("2.", "Two") + word("1.", "One again", { list: 1 }))).toEqual(["1. One", "2. Two", "1. One again"]);
    expect(outline(`${word("1)", "One")}<p class=MsoNormal>Between</p>${word("2)", "Two")}`)).toEqual(["1. One", "p: Between", "2. Two"]);
    expect(outline(word("·", "A bullet") + word("1.", "A number", { list: 1 }))).toEqual(["- A bullet", "1. A number"]);
  });

  it("keeps an item's second paragraph in it, a list that begins further in, and one in a table's cell", () => {
    expect(outline(`${word("·", "One")}<p class=MsoListParagraphCxSpMiddle style='margin-left:36.0pt'>More of one<o:p></o:p></p>${word("·", "Two")}`)).toEqual(["- One / More of one", "- Two"]);
    expect(outline(word("o", "Inner", { level: 2 }) + word("·", "Outer") + word("o", "Inner again", { level: 2 }))).toEqual(["- Inner", "- Outer", "  - Inner again"]);
    expect(outline(`<table><tr><td>${word("·", "In a cell")}</td></tr></table>`)).toEqual(["- In a cell"]);
  });

  it("keeps a numbered heading a heading, without the number", () => {
    expect(outline(word("2.1", "Water").replace(/<p /g, "<h2 ").replace(/<\/p>/g, "</h2>"))).toEqual(["h2: Water"]);
  });
});

describe("lists pasted from Word on the web", () => {
  const item = (tag: "ul" | "ol", text: string, level = 1, start = 1) =>
    `<div class="ListContainerWrapper SCXW1 BCX8" style="margin:0px;position:relative"><${tag} class="BulletListStyle1 SCXW1 BCX8" role="list"${tag === "ol" ? ` start="${start}"` : ""} style="margin:0px;overflow:visible"><li data-leveltext="" data-font="Symbol" data-listid="1" aria-setsize="-1" data-aria-posinset="${start}" data-aria-level="${level}" role="listitem" class="OutlineElement Ltr SCXW1 BCX8" style="margin:0px 0px 0px ${24 * level}px"><p class="Paragraph SCXW1 BCX8" paraid="1"><span class="TextRun SCXW1 BCX8"><span class="NormalTextRun SCXW1 BCX8">${text}</span></span><span class="EOP SCXW1 BCX8" data-ccp-props="{}">&nbsp;</span></p></li></${tag}></div>`;

  it("puts the items, each in a list of its own, together by level", () => {
    const html = `<div class="OutlineElement Ltr"><p class="Paragraph">Before</p></div>${item("ul", "Kindling")}${item("ul", "Dry birch", 2)}${item("ul", "A torch")}${item("ol", "First", 1, 1)}${item("ol", "Second", 1, 2)}`;
    expect(outline(html)).toEqual(["div: Before", "- Kindling", "  - Dry birch", "- A torch", "1. First", "2. Second"]);
  });
});

describe("lists pasted from Google Docs", () => {
  it("puts a nested list into the item before it", () => {
    const li = (text: string, level: number) => `<li dir="ltr" style="list-style-type:disc;font-size:11pt" aria-level="${level}"><p dir="ltr" style="line-height:1.38" role="presentation"><span style="font-weight:400">${text}</span></p></li>`;
    const html = `<b style="font-weight:normal;" id="docs-internal-guid-1"><ul style="margin-top:0">${li("Kindling", 1)}<ul>${li("Dry birch", 2)}<ol>${li("Split", 3)}</ol></ul>${li("A torch", 1)}</ul></b>`;
    expect(outline(html)).toEqual(["- Kindling", "  - Dry birch", "    1. Split", "- A torch"]);
  });
});

it("leaves other HTML, and the editor's own copy, as they are", () => {
  for (const html of ["<ul><li>One<ul><li>Two</li></ul></li></ul>", `<p data-pm-slice="1 1 []" data-aria-level="1">x</p>`, "<p>mso-list</p>"]) expect(withPastedLists(html)).toBe(html);
});
