#!/usr/bin/env node
// Packs the @aronia-cms/* npm packages at one version (docs/spec/02-architecture.md, "One version for everything"): every
// package's version is stamped with the version given, the same one `dotnet pack -p:Version=` stamps on the NuGet
// packages and the template pins, and `pnpm pack` turns each `workspace:*` dependency into that version. The
// package.json files are restored afterwards, so no tracked file changes. Each package gets the repository's LICENSE
// (MPL-2.0) for the pack and loses it again. The CLI's wrapper (`aronia-cms`) gets its platform
// packages as optional dependencies. Build the packages first (`pnpm build`).
//
//   node scripts/pack-npm.mjs <version> <output folder>
import { execFileSync } from "node:child_process";
import { copyFileSync, readFileSync, readdirSync, rmSync, writeFileSync, mkdirSync } from "node:fs";
import { join, resolve } from "node:path";

const [version, out] = process.argv.slice(2);
if (!version || !out || !/^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$/.test(version)) {
  console.error("usage: node scripts/pack-npm.mjs <semver version> <output folder>");
  process.exit(2);
}
const root = resolve(import.meta.dirname, "..");
// Private packages (the review UI, which the host embeds) aren't published.
const packages = readdirSync(join(root, "packages"), { withFileTypes: true })
  .filter((d) => d.isDirectory())
  .map((d) => join(root, "packages", d.name, "package.json"))
  .filter((file) => JSON.parse(readFileSync(file, "utf8")).private !== true);
const originals = new Map(packages.map((file) => [file, readFileSync(file, "utf8")]));
mkdirSync(resolve(out), { recursive: true });
try {
  // The CLI's wrapper (`aronia-cms`, npx aronia-cms) depends on its platform packages at the same version, optionally: a
  // package manager installs the one whose os and cpu fit (scripts/pack-cli-npm.mjs packs them from the binaries).
  const { PLATFORMS } = await import(join(root, "packages/aronia-cms/dist/platform.js"));
  for (const [file, text] of originals) {
    const json = JSON.parse(text);
    json.version = version;
    if (json.name === "aronia-cms") {
      json.optionalDependencies = Object.fromEntries(Object.keys(PLATFORMS).map((key) => [`@aronia-cms/cli-${key}`, version]));
    }
    writeFileSync(file, JSON.stringify(json, null, 2) + "\n");
  }
  for (const file of packages) {
    copyFileSync(join(root, "LICENSE"), join(file, "..", "LICENSE"));
    execFileSync("pnpm", ["pack", "--pack-destination", resolve(out)], { cwd: join(file, ".."), stdio: ["ignore", "ignore", "inherit"] });
  }
} finally {
  for (const [file, text] of originals) writeFileSync(file, text);
  for (const file of packages) rmSync(join(file, "..", "LICENSE"), { force: true });
}
