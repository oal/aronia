// The caret where a person clicked on the page, found again in the field's text (`caretPlace.ts`).
import { readCaretPlace } from "@aronia-cms/preview/protocol";
import { describe, expect, it } from "vitest";
import { findPlace, type CaretPlace } from "../src/editor/caretPlace.js";

const place = (text: string, at: number, more: Partial<CaretPlace> = {}): CaretPlace => ({ text, nth: 0, at, from: at, to: at, ...more });

describe("the place in the field's text", () => {
  it("is the same block and letter, whatever spaces the page's template adds", () => {
    expect(findPlace(["First.", "Serve it now."], place("\n   Serve  it now.\n", 11))).toEqual({ block: 1, from: 6, to: 6 });
    // Before a word, not after the one before it.
    expect(findPlace(["Serve it"], place("Serve it", 6))).toEqual({ block: 0, from: 6, to: 6 });
    expect(findPlace(["Serve it"], place("Serve it", 5))).toEqual({ block: 0, from: 5, to: 5 });
  });

  it("is the word for a double-click", () => {
    expect(findPlace(["good bread and"], place("good bread and", 7, { from: 5, to: 10, select: true }))).toEqual({ block: 0, from: 5, to: 10 });
  });

  it("tells blocks with the same text apart by their order", () => {
    expect(findPlace(["Same", "Other", "Same"], place("Same", 4, { nth: 1 }))?.block).toBe(2);
  });

  it("is in the paragraph clicked of a plain text drawn as several", () => {
    expect(findPlace(["One line.\n\nTwo lines."], place("Two lines.", 4))).toEqual({ block: 0, from: 15, to: 15 });
  });

  it("is nowhere when the text isn't there", () => {
    expect(findPlace(["One", "Two"], place("Three", 2))).toBeNull();
    expect(findPlace(["One"], place("  ", 1))).toBeNull();
  });

  it("is read only from a whole message", () => {
    expect(readCaretPlace({ text: "abc", nth: 0, at: 1, from: 0, to: 3, select: true })).toEqual({ text: "abc", nth: 0, at: 1, from: 0, to: 3, select: true });
    for (const bad of [null, "x", {}, { text: "abc", nth: 0, at: 9, from: 0, to: 3 }, { text: "abc", nth: -1, at: 1, from: 0, to: 3 }, { text: "abc", nth: 0, at: 1, from: 2, to: 3 }]) expect(readCaretPlace(bad)).toBeUndefined();
  });
});
