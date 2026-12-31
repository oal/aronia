// Where a link goes is said after its text (13, Where a link goes): its whole address in reviews, its host in an answer.
import { cleanup, render } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import type { Mark, RichText } from "@aronia-cms/richtext";
import { ReviewText } from "../src/components/ReviewText.js";
import { I18nProvider } from "../src/i18n/i18n.js";
import { addressWithHost, linkHost, showsHost, visibleAddress, type LinkTargets } from "../src/model/links.js";

afterEach(cleanup);

const link = (href: string, title?: string): Mark => ({ type: "link", attrs: { kind: "external", href, ...(title ? { title } : {}) } });
const entry = "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01";
const internal = (anchor?: string): Mark => ({ type: "link", attrs: { kind: "internal", ref: { id: entry, type: "article", sys: { title: "Opening hours", url: "/hours" } }, ...(anchor ? { anchor } : {}) } });

function shown(content: [string, ...Mark[]][], show?: "address" | "host", titles?: LinkTargets): string {
  const doc: RichText = { type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: content.map(([text, ...marks]) => ({ type: "text", text, ...(marks.length > 0 ? { marks } : {}) })) }] };
  const { container } = render(
    <I18nProvider lang="en">
      <ReviewText value={doc} titles={titles} {...(show ? { show } : {})} />
    </I18nProvider>,
  );
  for (const hidden of container.querySelectorAll(".visually-hidden")) hidden.remove();
  const text = container.textContent;
  cleanup();
  return text;
}

describe("a link's address", () => {
  it("is written after its text, once, also when marks split the text", () => {
    const guide = "https://example.org/guide";
    expect(shown([["See "], ["our ", link(guide)], ["new", link(guide), { type: "bold" }], [" guide", link(guide)], [" first."]])).toBe("See our new guide (https://example.org/guide) first.");
    expect(shown([["one", link("https://example.org/1")], ["two", link("https://example.org/2")]])).toBe("one (https://example.org/1)two (https://example.org/2)");
    // One mark object for the whole link, as the Markdown parser may give it.
    const shared = link(guide);
    expect(shown([["our ", shared], ["guide", shared, { type: "italic" }]])).toBe("our guide (https://example.org/guide)");
  });

  it("isn't repeated when the text is the address, and carries the link's title", () => {
    expect(shown([["https://example.org/", link("https://example.org/")]])).toBe("https://example.org/");
    expect(shown([["https://example.org/", link("https://example.net/")]])).toBe("https://example.org/ (https://example.net/)");
    expect(shown([["Read", link("https://example.org/", "All of it")]])).toBe("Read (https://example.org/, title: All of it)");
  });

  it("is the entry's title for an internal link", () => {
    expect(shown([["when we open", internal("easter")]])).toBe("when we open (Opening hours, /hours#easter)");
    expect(shown([["Opening hours", internal()]])).toBe("Opening hours (/hours)");
  });

  it("is the entry's id where it has no address, whether it is untitled, unreadable or not read yet", () => {
    const bare: Mark = { type: "link", attrs: { kind: "internal", ref: { id: entry, type: "article" } as never } };
    const to = (target: { title: string | null; url?: string | null } | null) => shown([["the guide", bare]], "address", new Map([[entry, target]]));
    expect(to({ title: "Guide", url: "/guide" })).toBe("the guide (Guide, /guide)");
    expect(to({ title: "Guide", url: null })).toBe(`the guide (Guide, ${entry})`);
    expect(to({ title: null, url: "/guide" })).toBe("the guide (Untitled, /guide)");
    expect(to({ title: null, url: null })).toBe(`the guide (Untitled, ${entry})`);
    expect(to(null)).toBe(`the guide (an entry you don't have access to, ${entry})`);
    expect(shown([["the guide", bare]], "address", new Map([[entry, { title: null, url: null, failed: true }]]))).toBe(`the guide (an entry that couldn't be loaded, ${entry})`);
    expect(shown([["the guide", bare]])).toBe(`the guide (${entry})`);
    expect(shown([["when we open", internal("a\u200bb")]])).toBe("when we open (Opening hours, /hours#a%E2%80%8Bb)");
    // An answer names external hosts only, as before.
    expect(shown([["the guide", bare]], "host")).toBe("the guide");
    expect(shown([["when we open", internal("easter")]], "host")).toBe("when we open (Opening hours #easter)");
  });

  it("shows characters nobody sees", () => {
    expect(visibleAddress("https://example.org/a\u202eb\u200bc d\u3164")).toBe("https://example.org/a%E2%80%AEb%E2%80%8Bc%20d%E3%85%A4");
    expect(visibleAddress("https://example.org/blåbær?q=1#a")).toBe("https://example.org/blåbær?q=1#a");
    expect(visibleAddress("https://example.org/\ud800")).toBe("https://example.org/\ud800");
  });
});

it("keeps the direction set in a title from the address after it", () => {
  const title = "Guide \u202eediug";
  const mark: Mark = { type: "link", attrs: { kind: "internal", ref: { id: entry, type: "article" } as never, title } };
  const doc: RichText = { type: "doc", attrs: { schemaVersion: 1 }, content: [{ type: "paragraph", content: [{ type: "text", text: "Read", marks: [mark] }] }] };
  const { container } = render(
    <I18nProvider lang="en">
      <ReviewText value={doc} titles={new Map([[entry, { title, url: "/guide" }]])} />
    </I18nProvider>,
  );
  const note = container.querySelector(".link-note")!;
  expect([...note.querySelectorAll("bdi")].map((e) => e.textContent)).toEqual([title, `title: ${title}`]);
  for (const isolated of note.querySelectorAll("bdi, .visually-hidden")) isolated.remove();
  expect(note.textContent).toBe("(, /guide, )");
});

describe("an address whose host isn't plain", () => {
  const behind = "https://cms.example.com@example.org/a";
  const lookalike = "https://ex\u0430mple.com/";
  it("names the host it goes to", () => {
    expect(addressWithHost(behind)).toBe(`${behind} → example.org`);
    expect(addressWithHost(lookalike)).toBe(`${lookalike} → ${linkHost(lookalike)}`);
    expect(shown([[behind, link(behind)]])).toBe(`${behind} (${behind} → example.org)`);
    expect(shown([[behind, link(behind)]], "host")).toBe(`${behind} (example.org)`);
    expect(shown([[lookalike, link(lookalike)]], "host")).toBe(`${lookalike} (${linkHost(lookalike)})`);
  });

  it("is left alone when it is", () => {
    for (const plain of ["https://example.org", "HTTPS://Example.org/A?b#c", "//example.org/a", "/admin/people", "mailto:post@example.org", "https://example.org:8443/"]) expect(showsHost(plain), plain).toBe(true);
    for (const not of [behind, lookalike, "https:\\\\example.org", "https://a@example.org//example.org/"]) expect(showsHost(not), not).toBe(false);
  });
});

describe("a link's host, in an answer", () => {
  const page = "https://cms.example.com/admin/entries/1";
  it("is the one the browser goes to", () => {
    expect(linkHost("https://example.org/a/b", page)).toBe("example.org");
    expect(linkHost("https://cms.example.com@example.org:8443/", page)).toBe("example.org:8443");
    expect(linkHost("//example.org/a", page)).toBe("example.org");
    expect(linkHost("https://ex\u0430mple.org/", page)).toBe("xn--exmple-4nf.org");
    expect(linkHost("https://cms.example.com/admin/", page)).toBe("cms.example.com");
    expect(linkHost("/admin/people", page)).toBe("/admin/people");
    expect(linkHost("mailto:post@example.org", page)).toBe("mailto:post@example.org");
    expect(linkHost("https://[", page)).toBe("https://[");
  });

  it("follows the text unless the text says it", () => {
    expect(shown([["the shop's page", link("https://example.org/shop")]], "host")).toBe("the shop's page (example.org)");
    expect(shown([["example.org", link("https://example.org/shop")]], "host")).toBe("example.org");
    expect(shown([["https://example.org/shop", link("https://example.org/shop")]], "host")).toBe("https://example.org/shop");
    expect(shown([["https://example.org/shop", link("https://example.net/shop")]], "host")).toBe("https://example.org/shop (example.net)");
  });
});
