// @vitest-environment happy-dom
// The words a comment quotes (docs/spec/15-comments.md): which field a text on the page is of, a selection as a quote of it,
// and the quote found again. Never a stega mark in one.
import { afterEach, describe, expect, it } from "vitest";
import { hasStega, stegaEncode, stegaEncodeBefore } from "../src/index.js";
import { fieldTexts, findQuote, piecesOf, quoteOf, selectedIn } from "../src/quote.js";

const after = (text: string, path: string, entry = "e1") => stegaEncode(text, `${entry}:en:${path}`);
const before = (text: string, path: string) => stegaEncodeBefore(text, `e1:en:${path}`);
const ignored = (node: Node) => (node.nodeType === 1 ? (node as Element) : node.parentElement)?.closest("[data-aronia-ui],script") != null;
const fields = () => fieldTexts(document.body, ignored);
const said = () => fields().map((f) => [f.ref.path, f.text]);
/** A selection from the first `from` in the page's text nodes to the end of the first `to` after it. */
function select(from: string, to: string): Range {
  const range = document.createRange();
  const walker = document.createTreeWalker(document.body, 4);
  let started = false;
  for (let node = walker.nextNode() as Text | null; node !== null; node = walker.nextNode() as Text | null) {
    if (!started && node.data.includes(from)) {
      range.setStart(node, node.data.indexOf(from));
      started = true;
    }
    if (started && node.data.includes(to)) {
      range.setEnd(node, node.data.indexOf(to) + to.length);
      break;
    }
  }
  return range;
}
const quoted = (from: string, to = from) => {
  const at = selectedIn(fields(), select(from, to));
  return at === null ? null : { path: at.field.ref.path, entry: at.field.ref.entry, ...quoteOf(at.field, at.from, at.to) };
};

afterEach(() => void (document.body.innerHTML = ""));

describe("the fields of a page", () => {
  it("reads plain values, each with its own mark, and a whole rich text over its blocks, lists and formatting", () => {
    document.body.innerHTML = `<h1>${after("Hello", "title")}</h1><p><a>${after("Kari Nes", "name", "a1")}</a> wrote this</p>
      <div><p>${before("Take the ", "body")}<b>funicular</b>\n up.</p><ul><li><strong>${before("One", "body")}</strong> first</li><li>Two</li></ul><p>Static</p></div>`;
    expect(said()).toEqual([["title", "Hello"], ["name", "Kari Nes"], ["body", "Take the funicular up. One first Two"]]);
  });

  it("reads an element with an address, without the texts inside it that are another field's, hints or the overlay's own", () => {
    document.body.innerHTML = `<section data-aronia="e1:en:body"><p>One<br>two</p><div data-aronia="e1:en:body[k:a].text">Inner</div><p>${after("A name", "name", "a1")}</p><span class="aronia-hint">Body</span><div data-aronia-ui>x</div><p>three</p></section>`;
    expect(said()).toEqual([["body", "One two three"], ["body[k:a].text", "Inner"], ["name", "A name"]]);
  });
});

describe("a selection", () => {
  it("is a quote with what stands beside it, across formatting and blocks, without marks", () => {
    document.body.innerHTML = `<p>${before("Bergen is a city you walk. Start ", "body")}<em>early</em>, before the cruise ships.</p><p>${before("Then follow the wharf.", "body")}</p>`;
    expect(quoted("early", "before the")).toMatchObject({ path: "body", quote: "early, before the", before: "ergen is a city you walk. Start ".slice(-32), after: " cruise ships. Then follow the wh" .slice(0, 32) });
    const over = quoted("cruise", "Then")!;
    expect(over.quote).toBe("cruise ships. Then");
    expect(hasStega(JSON.stringify(over))).toBe(false);
  });

  it("keeps to the field it begins in, and to the words of it", () => {
    document.body.innerHTML = `<h1>${after("A weekend in Bergen", "title")}</h1><p>${after("Three days", "summary")}</p><p>No address</p>`;
    expect(quoted("weekend", "Three")).toMatchObject({ path: "title", quote: "weekend in Bergen", after: "" });
    expect(quoted("address")).toBeNull();
  });

  it("is cut at a word where it is too long", () => {
    document.body.innerHTML = `<p>${before(`${"word ".repeat(200)}end`, "body")}</p>`;
    const { quote } = quoted("word", "end")!;
    expect(quote.length).toBeLessThanOrEqual(500);
    expect(quote.endsWith("word")).toBe(true);
  });
});

describe("a quote", () => {
  it("is found over blocks and odd whitespace, and of several alike the one with the same neighbors", () => {
    const text = "We open at ten. On Sundays we open at ten too.";
    expect(findQuote(text, { quote: "open\n at  ten", before: "On Sundays we ", after: " too." })).toMatchObject({ from: 30, to: 41 });
    expect(findQuote(text, { quote: "open at ten", before: "We ", after: ". On" })).toMatchObject({ from: 3 });
    expect(findQuote(text, { quote: "open at nine" })).toBeNull();
    expect(findQuote(text, { quote: " " })).toBeNull();
  });

  it("is the page's own pieces of text, past the marks", () => {
    document.body.innerHTML = `<p>${before("Start at ", "body")}<a>Bryggen</a> early</p>`;
    const field = fields()[0]!;
    const at = findQuote(field.text, { quote: "at Bryggen early" })!;
    expect(piecesOf(field, at.from, at.to).map(({ node, start, end }) => node.data.slice(start, end))).toEqual(["at ", "Bryggen", " early"]);
  });
});

describe("whole characters", () => {
  const family = "👩‍👩‍👧"; // 8 UTF-16 units, one character
  const wellFormed = (text: string) => !/\p{Surrogate}/u.test(text);

  it("are never cut in the text on each side, nor in a long quote", () => {
    for (let pad = 0; pad < 9; pad++) {
      document.body.innerHTML = `<p>${before(`${"a".repeat(pad)}${family.repeat(6)}${"b".repeat(pad)}word${"c".repeat(pad)}${family.repeat(6)}`, "body")}</p>`;
      const said = quoted("word")!;
      for (const side of [said.before, said.after]) {
        expect(side.length).toBeLessThanOrEqual(32);
        expect(side.length).toBeGreaterThan(20);
        expect(wellFormed(side)).toBe(true);
        // Only whole families: no lone joiner or half of one.
        expect(side.replace(/^a*/, "").replaceAll(family, "").replace(/[abc]/g, "")).toBe("");
      }
    }
    document.body.innerHTML = `<p>${before(`x${family.repeat(100)}`, "body")}</p>`;
    const long = quoted("x", family.repeat(100))!;
    expect(long.quote.length).toBeLessThanOrEqual(500);
    expect(long.quote.slice(1).replaceAll(family, "")).toBe("");
  });
});

describe("hidden text", () => {
  it("isn't in a quote, nor in what stands beside it", () => {
    document.body.innerHTML = `<p>${before("Open ", "body")}<span style="display:none"><b>secret</b></span><span style="visibility:hidden">hush</span>every day</p>`;
    expect(said()).toEqual([["body", "Open every day"]]);
    expect(quoted("Open", "every")).toMatchObject({ quote: "Open every", after: " day" });
  });
});
