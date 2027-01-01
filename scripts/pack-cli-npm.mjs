#!/usr/bin/env node
// Packs the native aronia binaries as npm platform packages (docs/spec/08-agents.md#install-and-connect): one
// `@aronia-cms/cli-<os>-<cpu>` per binary found, with `os` and `cpu` set so a package manager installs only the one that
// fits, the binary in bin/. The wrapper `aronia-cms` (packages/aronia-cms, packed by scripts/pack-npm.mjs at the same version)
// lists them as optional dependencies and runs the one installed. The platforms come from the wrapper's own table
// (build it first: `pnpm build`).
//
//   node scripts/pack-cli-npm.mjs <version> <binaries folder: <rid>/aronia[.exe]> <output folder>
import { execFileSync } from "node:child_process";
import { chmodSync, copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";

const [version, binaries, out] = process.argv.slice(2);
if (!version || !binaries || !out || !/^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$/.test(version)) {
  console.error("usage: node scripts/pack-cli-npm.mjs <semver version> <binaries folder> <output folder>");
  process.exit(2);
}
const root = resolve(import.meta.dirname, "..");
const { PLATFORMS } = await import(join(root, "packages/aronia-cms/dist/platform.js"));
// The licence (MPL-2.0, its text beside the binary) and repository are the wrapper's; the bundled docs' CC BY-SA
// 4.0 notice ships as LICENSE-docs.md.
const wrapper = JSON.parse(readFileSync(join(root, "packages/aronia-cms/package.json"), "utf8"));
mkdirSync(resolve(out), { recursive: true });
let packed = 0;
for (const [key, { rid, executable }] of Object.entries(PLATFORMS)) {
  const binary = join(resolve(binaries), rid, executable);
  if (!existsSync(binary)) continue;
  const [os, cpu] = key.split("-");
  const dir = mkdtempSync(join(tmpdir(), `aronia-cli-${key}-`));
  try {
    mkdirSync(join(dir, "bin"));
    copyFileSync(binary, join(dir, "bin", executable));
    chmodSync(join(dir, "bin", executable), 0o755);
    copyFileSync(join(root, "LICENSE"), join(dir, "LICENSE"));
    copyFileSync(join(root, "src", "Aronia.Cli", "Docs", "LICENSE.md"), join(dir, "LICENSE-docs.md"));
    writeFileSync(join(dir, "package.json"), JSON.stringify({
      name: `@aronia-cms/cli-${key}`,
      version,
      description: `The aronia CLI's native binary for ${key} (${rid}); installed by the aronia-cms package (npx aronia-cms).`,
      license: wrapper.license,
      repository: wrapper.repository,
      os: [os],
      cpu: [cpu],
      files: ["bin", "LICENSE", "LICENSE-docs.md"],
      preferUnplugged: true,
    }, null, 2) + "\n");
    execFileSync("npm", ["pack", "--pack-destination", resolve(out)], { cwd: dir, stdio: ["ignore", "ignore", "inherit"] });
    packed++;
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}
if (packed === 0) {
  console.error(`No binaries found under ${binaries} (expected <rid>/aronia or <rid>/aronia.exe for ${Object.values(PLATFORMS).map((p) => p.rid).join(", ")}).`);
  process.exit(1);
}
console.log(`Packed ${packed} platform package(s) into ${out}.`);
