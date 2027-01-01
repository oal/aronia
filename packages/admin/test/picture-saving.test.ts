// A picture's form in FormSaving (packages/admin/src/editor/saving.ts) while the entry shows the same picture at more than one path.
import { describe, expect, it } from "vitest";
import type { AuthoringClient } from "@aronia-cms/client/authoring";
import { FormSaving } from "../src/editor/saving.js";
import { EditorSession, type Entry } from "../src/editor/session.js";
import { sessionOptions } from "../src/editor/useFormValue.js";
import { readForm } from "../src/model/form.js";

const PICTURE = "0195f3b0-0000-7000-8000-0000000003a1";
const api = { call: async () => { throw new Error("unexpected call"); } } as unknown as AuthoringClient;
const manifest = {
  types: [
    {
      key: "article",
      kind: "page",
      name: "Article",
      fields: [
        { key: "hero", kind: "asset", targets: ["image"] },
        { key: "thumb", kind: "asset", targets: ["image"] },
      ],
    },
    { key: "image", kind: "asset", name: "Image", assetKind: "image", fields: [{ key: "alt", kind: "text" }] },
  ],
  objects: [],
  enums: [],
  labels: {},
};
const sys = { site: "main", version: null, revision: 2, status: "changed", title: "Hello", url: null, locales: [], createdAt: "2026-11-01T08:00:00Z", updatedAt: "2026-11-29T09:00:00Z", publishedAt: null, firstPublishedAt: null, parent: null, leases: [] };
const entry = (id: string, type: string, fields: { [key: string]: string | { id: string; type: string } | null }): Entry => ({ id, type, locale: null, sys: { ...sys, site: type === "image" ? null : "main" }, fields }) as unknown as Entry;

function open() {
  const model = readForm(manifest as never, "en");
  const type = model.types.get("article")!;
  const page = entry("page-1", "article", { hero: { id: PICTURE, type: "image" }, thumb: { id: PICTURE, type: "image" } });
  const session = new EditorSession(api, { entry: page.id, locale: null, changeset: null }, page, sessionOptions(model, type));
  const saving = new FormSaving(api, { session, model, type });
  const picture = saving.picture(entry(PICTURE, "image", { alt: "A lake" }), model.types.get("image")!);
  return { session, saving, picture };
}

describe("a picture shown at more than one path", () => {
  it("stays used while any live path still references it, and goes when the last one clears", () => {
    const { session, saving, picture } = open();
    const showHero = saving.showPicture(picture, "hero");
    const showThumb = saving.showPicture(picture, "thumb");
    expect([...picture.paths]).toEqual(["hero", "thumb"]);
    expect(saving.usedPictures).toEqual([PICTURE]);
    session.set("thumb", null);
    expect(saving.usedPictures).toEqual([PICTURE]);
    showThumb();
    expect([...picture.paths]).toEqual(["hero"]);
    expect(saving.usedPictures).toEqual([PICTURE]);
    session.set("hero", null);
    expect(saving.usedPictures).toEqual([]);
    showHero();
    expect([...picture.paths]).toEqual([]);
  });

  it("counts rows that show the same path, and drops a path when its last row goes", () => {
    const { saving, picture } = open();
    const showFirst = saving.showPicture(picture, "hero");
    const showSecond = saving.showPicture(picture, "hero");
    expect([...picture.paths]).toEqual(["hero"]);
    showFirst();
    expect([...picture.paths]).toEqual(["hero"]);
    expect(saving.usedPictures).toEqual([PICTURE]);
    showSecond();
    expect([...picture.paths]).toEqual([]);
    expect(saving.usedPictures).toEqual([]);
  });
});
