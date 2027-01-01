#!/usr/bin/env node
// Packs the @aronia-cms/* npm packages at one version (docs/spec/02-architecture.md, "One version for everything"): every
// package's version is stamped with the version given, the same one `dotnet pack -p:Version=` stamps on the NuGet
// packages and the template pins, and each `workspace:` dependency becomes that version (here, as `pnpm pack` would, so
// that a copy of the tree without node_modules packs too: scripts/e2e-pack.sh). The package.json files are restored
// afterwards, so no tracked file changes. Each package gets the repository's LICENSE
// (MPL-2.0) for the pack and loses it again. Nothing is packed while a package has no `dist` or one of its source maps
// doesn't carry its sources (`inlineSources` in its tsconfig.build.json): only `dist` is published, so a map pointing
// at `src/` would point at nothing. The CLI's wrapper (`aronia-cms`) gets its platform packages as optional
// dependencies. Build the packages first (`pnpm build`).
//
//   node scripts/pack-npm.mjs <version> <output folder>
import { execFileSync } from "node:child_process";
import { copyFileSync, existsSync, readFileSync, readdirSync, rmSync, writeFileSync, mkdirSync } from "node:fs";
import { join, relative, resolve } from "node:path";

const [version, out] = process.argv.slice(2);
if (!version || !out || !/^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$/.test(version)) {
  console.error("usage: node scripts/pack-npm.mjs <semver version> <output folder>");
  process.exit(2);
}
const root = resolve(import.meta.dirname, "..");
// Private packages (the review UI and the Forms admin extension, which the hosts embed) aren't published.
const packages = readdirSync(join(root, "packages"), { withFileTypes: true })
  .filter((d) => d.isDirectory())
  .map((d) => join(root, "packages", d.name, "package.json"))
  .filter((file) => JSON.parse(readFileSync(file, "utf8")).private !== true);
const unbuilt = packages.filter((file) => !existsSync(join(file, "..", "dist")));
if (unbuilt.length > 0) {
  console.error(`These packages have no dist (run pnpm build first):\n${unbuilt.map((file) => `  ${relative(root, join(file, ".."))}`).join("\n")}`);
  process.exit(1);
}
// Every source map in a package's dist must carry its sources: an app's bundler reads them from node_modules.
const mapsWithoutSources = packages.flatMap((file) => {
  const dist = join(file, "..", "dist");
  return readdirSync(dist, { recursive: true }).filter((name) => String(name).endsWith(".map")).map((name) => join(dist, String(name))).filter((map) => {
    const json = JSON.parse(readFileSync(map, "utf8"));
    const sources = json.sources ?? [];
    const sourcesContent = json.sourcesContent ?? [];
    return sources.length > 0 && (sourcesContent.length !== sources.length || sourcesContent.some((text) => typeof text !== "string"));
  });
});
if (mapsWithoutSources.length > 0) {
  console.error(`These source maps don't carry their sources (set "inlineSources": true in the package's tsconfig.build.json and build again):\n${mapsWithoutSources.map((map) => `  ${relative(root, map)}`).join("\n")}`);
  process.exit(1);
}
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
    for (const field of ["dependencies", "devDependencies", "peerDependencies", "optionalDependencies"]) {
      for (const [name, range] of Object.entries(json[field] ?? {})) {
        if (!range.startsWith("workspace:")) continue;
        const prefix = { "workspace:*": "", "workspace:^": "^", "workspace:~": "~" }[range];
        if (prefix === undefined) throw new Error(`${json.name}: ${name} is "${range}"; only workspace:*, workspace:^ and workspace:~ are stamped`);
        json[field][name] = prefix + version;
      }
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
