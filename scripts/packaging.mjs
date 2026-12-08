#!/usr/bin/env node
// Fills the package-manager templates under packaging/ (docs/spec/08-agents.md#install-and-connect) from a release's
// checksums: the Homebrew formula for a tap and the winget manifests, with each archive's download URL on the GitHub
// release and its SHA-256. The release workflow runs it and attaches the results to the draft release; nothing is
// published from here.
//
//   node scripts/packaging.mjs <version> <SHA256SUMS> <output folder> --repo owner/name
//
// SHA256SUMS has `sha256sum`'s lines: `<hex>  aronia-<version>-<rid>.tar.gz` (or `.zip` for Windows).
import { mkdirSync, readFileSync, readdirSync, writeFileSync } from "node:fs";
import { join, resolve } from "node:path";

const args = process.argv.slice(2);
const option = (name, fallback) => {
  const at = args.indexOf(name);
  return at >= 0 ? args.splice(at, 2)[1] : fallback;
};
const repo = option("--repo", undefined);
const [version, sums, out] = args;
if (!version || !sums || !out || !/^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$/.test(version) || !repo || !/^[\w.-]+\/[\w.-]+$/.test(repo)) {
  console.error("usage: node scripts/packaging.mjs <version> <SHA256SUMS> <output folder> --repo owner/name");
  process.exit(2);
}
const root = resolve(import.meta.dirname, "..");
const values = {
  VERSION: version,
  HOMEPAGE: `https://github.com/${repo}`,
  RELEASE_URL: `https://github.com/${repo}/releases/tag/v${version}`,
};
for (const line of readFileSync(sums, "utf8").split("\n")) {
  const match = /^([0-9a-f]{64}) [ *](aronia-(.+)-(linux-x64|linux-arm64|osx-arm64|osx-x64|win-x64)\.(tar\.gz|zip))$/.exec(line.trim());
  if (!match) continue;
  const [, sha, file, fileVersion, rid] = match;
  if (fileVersion !== version) {
    console.error(`${file} is for ${fileVersion}, not ${version}.`);
    process.exit(1);
  }
  values[`SHA256_${rid}`] = sha;
  values[`URL_${rid}`] = `https://github.com/${repo}/releases/download/v${version}/${file}`;
}
const templates = [
  ["homebrew/aronia.rb.template", "homebrew/aronia.rb"],
  ...readdirSync(join(root, "packaging/winget")).filter((f) => f.endsWith(".template")).map((f) => [`winget/${f}`, `winget/${f.replace(/\.template$/, "")}`]),
];
for (const [template, target] of templates) {
  const text = readFileSync(join(root, "packaging", template), "utf8").replace(/\{\{([A-Za-z0-9_-]+)\}\}/g, (_, key) => {
    if (!(key in values)) {
      console.error(`${template} needs ${key}, which ${sums} doesn't give (is an archive missing?).`);
      process.exit(1);
    }
    return values[key];
  });
  mkdirSync(join(resolve(out), target, ".."), { recursive: true });
  writeFileSync(join(resolve(out), target), text);
}
console.log(`Wrote ${templates.length} file(s) into ${out}.`);
