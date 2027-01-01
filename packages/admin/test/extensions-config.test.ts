// The host's admin-config names its extensions before any extension code loads (ADR 0047): each one's API version,
// where its files are served, its script, styles and editors.
import { describe, expect, it } from "vitest";
import { readConfig, readExtensions } from "../src/config.js";

function documentWithConfig(config: unknown): Document {
  const doc = document.implementation.createHTMLDocument("admin");
  const meta = doc.createElement("meta");
  meta.name = "aronia-config";
  meta.content = JSON.stringify(config);
  doc.head.appendChild(meta);
  return doc;
}

describe("admin extension config", () => {
  it("reads the host's object of extensions, keyed by name", () => {
    const extensions = readExtensions({
      week: {
        api: 1,
        base: "/admin/static/ext/week/",
        script: "index-3f2a.js",
        styles: ["index-9b1c.css"],
        editors: ["week", "weekRange"],
      },
      plain: { api: 1, base: "/admin/static/ext/plain/", script: "index-a1.js", styles: [], editors: ["plain"] },
    });
    expect(extensions).toEqual([
      { name: "week", api: 1, base: "/admin/static/ext/week/", script: "index-3f2a.js", styles: ["index-9b1c.css"], editors: ["week", "weekRange"] },
      { name: "plain", api: 1, base: "/admin/static/ext/plain/", script: "index-a1.js", styles: [], editors: ["plain"] },
    ]);
  });

  it("leaves out malformed entries and clears wrong-typed lists", () => {
    expect(readExtensions(null)).toEqual([]);
    expect(readExtensions([])).toEqual([]);
    expect(readExtensions({ bad: null })).toEqual([]);
    expect(
      readExtensions({
        noApi: { base: "/admin/static/ext/noApi/", script: "index.js" },
        zeroApi: { api: 0, base: "/admin/static/ext/zeroApi/", script: "index.js" },
        floatApi: { api: 1.5, base: "/admin/static/ext/floatApi/", script: "index.js" },
        relativeBase: { api: 1, base: "admin/static/ext/relativeBase/", script: "index.js" },
        noSlashBase: { api: 1, base: "/admin/static/ext/noSlashBase", script: "index.js" },
        noScript: { api: 1, base: "/admin/static/ext/noScript/", script: "" },
        good: { api: 2, base: "/admin/static/ext/good/", script: "index.js", styles: ["a.css", 3, "", null], editors: ["week", null, ""] },
      }),
    ).toEqual([{ name: "good", api: 2, base: "/admin/static/ext/good/", script: "index.js", styles: ["a.css"], editors: ["week"] }]);
  });

  it("reads extensions from the page's aronia-config meta tag, and none when absent or malformed", () => {
    const doc = documentWithConfig({
      languages: ["en", "nb"],
      extensions: { week: { api: 1, base: "/admin/static/ext/week/", script: "index.js", styles: ["index.css"], editors: ["week"] } },
    });
    expect(readConfig(doc).extensions).toEqual([
      { name: "week", api: 1, base: "/admin/static/ext/week/", script: "index.js", styles: ["index.css"], editors: ["week"] },
    ]);
    expect(readConfig(document.implementation.createHTMLDocument("empty")).extensions).toEqual([]);
    const broken = document.implementation.createHTMLDocument("broken");
    const meta = broken.createElement("meta");
    meta.name = "aronia-config";
    meta.content = "{not json";
    broken.head.appendChild(meta);
    expect(readConfig(broken).extensions).toEqual([]);
  });
  it("reads a section's titles, icon and operations, and leaves a malformed section out", () => {
    const extensions = readExtensions({
      hours: {
        api: 1,
        base: "/admin/static/ext/hours/",
        script: "index.js",
        styles: [],
        editors: [],
        section: { titles: { en: "Hours", nb: "Timer", de: "" }, icon: "clock", operations: ["entries.find", 2, ""] },
      },
      badIcon: { api: 1, base: "/admin/static/ext/badIcon/", script: "index.js", section: { titles: { en: "Bad" }, icon: "", operations: ["entries.find"] } },
      noOperations: { api: 1, base: "/admin/static/ext/noOperations/", script: "index.js", section: { titles: { en: "Bad" }, icon: "clock", operations: [] } },
      noTitles: { api: 1, base: "/admin/static/ext/noTitles/", script: "index.js", section: { titles: {}, icon: "clock", operations: ["entries.find"] } },
      notObject: { api: 1, base: "/admin/static/ext/notObject/", script: "index.js", section: "forms" },
    });
    expect(extensions[0]).toEqual({
      name: "hours",
      api: 1,
      base: "/admin/static/ext/hours/",
      script: "index.js",
      styles: [],
      editors: [],
      section: { titles: { en: "Hours", nb: "Timer" }, icon: "clock", operations: ["entries.find"] },
    });
    for (const extension of extensions.slice(1)) expect(extension.section).toBeUndefined();
  });

});
