#!/usr/bin/env node
// Publishes the packages `scripts/pack-npm.mjs` packed to npm, the ones the project template pins, before the NuGet
// packages of the same version go up (.github/workflows/nuget.yml): a template that is out always finds its packages.
//
//   node scripts/publish-npm.mjs <version> <folder with the tarballs> [--dry-run]
//
// - A version npm already has is skipped, so a run that failed halfway can be run again. With other contents it stops the
//   run: NuGet would get the version from other code than npm has.
// - A package goes up after the ones it depends on.
// - The CLI's wrapper (`aronia-cms`) is left out: it belongs to the CLI's release, with its platform packages.
// - The `latest` tag follows the newest version until there is a stable one; from then on a prerelease is `next`. A version
//   older than `latest` never takes the tag.
//
// npm signs in with the workflow's OIDC token (trusted publishing, npm 11.5.1 or later), so no npm token is stored, and adds
// the provenance itself. Trusted publishing can't create a package: a new one's first version goes up by hand.
import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import { existsSync, readFileSync, readdirSync } from "node:fs";
import { join, resolve } from "node:path";
import { pathToFileURL } from "node:url";

const REGISTRY = "https://registry.npmjs.org";

/** Below zero when `a` is the older version (SemVer's precedence; build metadata doesn't count). */
export function compareVersions(a, b) {
  const parse = (version) => {
    const [core, ...pre] = version.split("+")[0].split("-");
    return { core: core.split(".").map(Number), pre: pre.length > 0 ? pre.join("-").split(".") : null };
  };
  const [x, y] = [parse(a), parse(b)];
  for (let i = 0; i < 3; i++) if (x.core[i] !== y.core[i]) return x.core[i] - y.core[i];
  if (!x.pre || !y.pre) return (x.pre ? 0 : 1) - (y.pre ? 0 : 1);
  for (let i = 0; i < Math.min(x.pre.length, y.pre.length); i++) {
    const [p, q] = [x.pre[i], y.pre[i]];
    if (p === q) continue;
    const [numberP, numberQ] = [/^\d+$/.test(p), /^\d+$/.test(q)];
    if (numberP && numberQ) return Number(p) - Number(q);
    if (numberP !== numberQ) return numberP ? -1 : 1;
    return p < q ? -1 : 1;
  }
  return x.pre.length - y.pre.length;
}

/** The dist-tag a version goes up with, given the one `latest` names now. */
export function tagFor(version, latest) {
  const prerelease = version.split("+")[0].includes("-");
  if (!latest) return "latest";
  if (prerelease && !latest.includes("-")) return "next";
  if (compareVersions(version, latest) < 0) return prerelease ? "next" : "previous";
  return "latest";
}

/** The packages with the ones they depend on first. */
export function inOrder(packages) {
  const byName = new Map(packages.map((p) => [p.name, p]));
  const ordered = new Set();
  const visit = (p) => {
    if (ordered.has(p)) return;
    for (const name of Object.keys({ ...p.dependencies, ...p.peerDependencies })) if (byName.has(name)) visit(byName.get(name));
    ordered.add(p);
  };
  packages.forEach(visit);
  return [...ordered];
}

/** What npm has of a package, or null when it has none. Anything else than an answer stops the release. */
async function published(name) {
  // npm's cache keeps an answer for minutes whatever the request says: a query of its own gets past it.
  const response = await fetch(`${REGISTRY}/${name.replace("/", "%2f")}?at=${Date.now()}`, { headers: { accept: "application/json" } });
  if (response.status === 404) return null;
  if (!response.ok) throw new Error(`npm answered ${response.status} for ${name}.`);
  return await response.json();
}

async function main([version, folder, flag]) {
  if (!version || !folder || (flag && flag !== "--dry-run")) {
    console.error("usage: node scripts/publish-npm.mjs <version> <folder with the tarballs> [--dry-run]");
    process.exit(2);
  }
  const packages = join(import.meta.dirname, "..", "packages");
  const ordered = inOrder(readdirSync(packages).map((name) => join(packages, name, "package.json")).filter(existsSync)
    .map((file) => JSON.parse(readFileSync(file, "utf8"))).filter((json) => json.private !== true && json.name !== "aronia-cms"));
  // Everything is checked before anything goes up.
  const todo = [];
  const problems = [];
  for (const { name } of ordered) {
    const tarball = resolve(join(folder, `${name.replace("@", "").replace("/", "-")}-${version}.tgz`));
    if (!existsSync(tarball)) {
      problems.push(`${name}: no tarball at ${tarball}`);
      continue;
    }
    const there = await published(name);
    if (!there) problems.push(`${name}: not on npm yet. Publish its first version by hand, then add its trusted publisher.`);
    else if (there.versions[version]) {
      const ours = `sha512-${createHash("sha512").update(readFileSync(tarball)).digest("base64")}`;
      if (there.versions[version].dist.integrity === ours) console.log(`${name}@${version} is on npm already: skipped.`);
      else problems.push(`${name}@${version} is on npm with other contents: release a new version.`);
    }
    else todo.push({ name, tarball, tag: tagFor(version, there["dist-tags"]?.latest) });
  }
  if (problems.length > 0) {
    console.error(problems.join("\n"));
    process.exit(1);
  }
  for (const { name, tarball, tag } of todo) {
    console.log(`${name}@${version} → ${tag}`);
    execFileSync("npm", ["publish", tarball, "--access", "public", "--tag", tag, "--registry", REGISTRY, ...(flag ? [flag] : [])], { stdio: "inherit" });
  }
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? "").href) await main(process.argv.slice(2));
