import { describe, expect, it } from "vitest";
import { anchorOf, byEntry, draftMark, inPageOrder, markOf, mayBeFixed, onPage, startsTicked, waitsForPerson, type Comment } from "../src/comments/model.js";

const comment = (id: string, more: object = {}) =>
  ({ id, entry: { id: "e1", type: "article", site: "main", title: "One", address: null, changeset: null }, anchor: { locale: null, path: null, quote: null, before: null, after: null }, body: id, state: "open", fixedIn: null, replies: [], ...more }) as unknown as Comment;
const on = (entry: string) => ({ entry: { id: entry, title: entry } });
const ids = (comments: readonly Comment[]) => comments.map((c) => c.id);

describe("which comments go to an agent", () => {
  it("starts with those nobody has fixed and no agent has answered", () => {
    expect(startsTicked(comment("a"))).toBe(true);
    expect(startsTicked(comment("a", { replies: [{ agent: false }] }))).toBe(true);
    expect(startsTicked(comment("a", { fixedIn: { changeset: "c" } }))).toBe(false);
    expect(mayBeFixed(comment("a", { state: "resolved" }))).toBe(false);
  });

  it("waits for a person once an agent answered last, until somebody has", () => {
    const asked = { agent: true };
    expect(waitsForPerson(comment("a", { replies: [asked] }))).toBe(asked);
    expect(startsTicked(comment("a", { replies: [asked] }))).toBe(false);
    expect(startsTicked(comment("a", { replies: [asked, { agent: false }] }))).toBe(true);
    expect(waitsForPerson(comment("a", { replies: [asked], fixedIn: { changeset: "c" } }))).toBeNull();
  });
});

describe("the order of a page's comments", () => {
  it("is the page's, with those it doesn't show after", () => {
    expect(ids(inPageOrder([comment("a"), comment("b"), comment("c"), comment("d")], ["c", "a"]))).toEqual(["c", "a", "b", "d"]);
  });

  it("takes in another entry's that the page shows, and leaves out another language's", () => {
    const own = [comment("a"), comment("nb", { anchor: { locale: "nb" } })];
    expect(ids(onPage(own, [comment("author", on("e2")), comment("far", on("e3"))], "e1", "en", ["author", "a"]))).toEqual(["author", "a"]);
    expect(ids(onPage(own, [], "e1", "nb", []))).toEqual(["a", "nb"]);
  });

  it("groups by entry, each once", () => {
    expect(byEntry([comment("a", on("e1")), comment("b", on("e2")), comment("c", on("e1"))]).map((g) => [g.entry.id, ids(g.comments)])).toEqual([["e1", ["a", "c"]], ["e2", ["b"]]]);
  });
});

describe("what a comment is on", () => {
  const draft = { entry: "e1", locale: "en", path: "body", quote: "words", before: "", after: " after" };

  it("gives the host only the parts that say something", () => {
    expect(anchorOf(draft)).toEqual({ entry: "e1", locale: "en", path: "body", quote: "words", after: " after" });
    expect(anchorOf({ entry: "e1", locale: null, path: null, quote: null, before: "", after: "" })).toEqual({ entry: "e1" });
  });

  it("gives the page the words to find, and the tone", () => {
    expect(draftMark(draft)).toMatchObject({ id: "draft", tone: "draft", quote: "words" });
    expect(markOf(comment("a"), "NB", "Nora Berg: a")).toEqual({ id: "a", entry: "e1", locale: null, path: null, tone: "open", label: "NB", name: "Nora Berg: a" });
    expect(markOf(comment("a", { fixedIn: { changeset: "c" } }), "Fixed", "a").tone).toBe("fixed");
  });
});
