import { describe, expect, it } from "vitest";
import { entryInPath } from "../src/editor/search.js";

describe("entryInPath", () => {
  it("finds an entry's id under the admin's path, with or without the base path or a trailing slash", () => {
    expect(entryInPath("/entries/abc")).toBe("abc");
    expect(entryInPath("/entries/abc/")).toBe("abc");
    expect(entryInPath("/admin/entries/abc")).toBe("abc");
    expect(entryInPath("/admin/entries/abc/")).toBe("abc");
  });

  it("decodes an entry's id and keeps a malformed escape as written", () => {
    expect(entryInPath("/admin/entries/%2Fabc")).toBe("/abc");
    expect(entryInPath("/admin/entries/%E0%A4%A")).toBe("%E0%A4%A");
  });

  it("finds no entry on another page or a path under an entry", () => {
    expect(entryInPath("/admin/entries/")).toBeNull();
    expect(entryInPath("/admin/entries/abc/edit")).toBeNull();
    expect(entryInPath("/admin/assets")).toBeNull();
    expect(entryInPath("/admin/changesets/abc")).toBeNull();
  });
});
