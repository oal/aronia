import { expect, test } from "vitest";
import { compareVersions, inOrder, tagFor } from "../../../scripts/publish-npm.mjs";

test("versions are ordered as SemVer orders them", () => {
  const ordered = ["0.0.0-stage", "0.1.0-alpha", "0.1.0-alpha.1", "0.1.0-alpha.beta", "0.1.0-preview.2", "0.1.0-preview.10", "0.1.0-rc-1", "0.1.0", "0.1.1-preview.1", "0.1.1", "0.10.0", "1.0.0"];
  for (const [i, a] of ordered.entries()) {
    for (const [j, b] of ordered.entries()) expect([a, b, Math.sign(compareVersions(a, b))]).toEqual([a, b, Math.sign(i - j)]);
  }
  expect(compareVersions("1.0.0+one", "1.0.0+two")).toBe(0);
});

test("latest follows the previews until there is a stable version, and never goes back", () => {
  expect(tagFor("0.1.0-preview.9", "0.1.0-preview.8")).toBe("latest");
  expect(tagFor("0.1.0-preview.10", "0.1.0-preview.9")).toBe("latest");
  expect(tagFor("0.1.0-preview.6", "0.1.0-preview.8")).toBe("next");
  expect(tagFor("0.1.0", "0.1.0-preview.8")).toBe("latest");
  expect(tagFor("0.2.0-preview.1", "0.1.0")).toBe("next");
  expect(tagFor("0.1.1", "0.2.0")).toBe("previous");
  expect(tagFor("0.1.0-preview.1", undefined)).toBe("latest");
});

test("a package goes up after the ones it depends on", () => {
  const packages = [
    { name: "astro", dependencies: { client: "*", preview: "*" } },
    { name: "preview", peerDependencies: { client: "*" } },
    { name: "client", dependencies: { richtext: "*", elsewhere: "1" } },
    { name: "richtext" },
  ];
  expect(inOrder(packages).map((p) => p.name)).toEqual(["richtext", "client", "preview", "astro"]);
});
