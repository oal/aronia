#!/usr/bin/env node
// Imports the Aronia docs into the CLI's embedded snapshot (docs/spec/08-agents.md#skills-and-agent-documentation):
// reads <base>/llms.txt, follows the links under /docs, fetches each page's Markdown view (/docs/x/y.md, /docs.md
// for the index), rewrites links to imported pages to the /docs/<page> form docs read accepts, and writes
// src/Aronia.Cli/Docs/pages/. A second run over the same site makes no diff. Nothing is written unless every page
// is fetched, validated and parsed.
//
//   node scripts/import-docs.mjs [base URL, default https://getaronia.com] [--allow-fewer-pages]
//
// The base URL is only where pages are fetched from: links in the pages are always resolved against
// https://getaronia.com, and only links to getaronia.com or the base URL's host are rewritten. A stored link to a
// non-getaronia base host fails the import.
//
// Leaves out /docs/compare/** and the tag pages. Refuses to replace a committed snapshot with fewer than 80% of its
// pages unless --allow-fewer-pages is passed (an empty target folder is allowed), non-Markdown pages, pages that
// don't start with '# ', pages with control characters other than tab/newline, and path file/directory conflicts.
// Node built-ins only.
import { mkdirSync, readdirSync, readFileSync, rmdirSync, rmSync, writeFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const DEFAULT_BASE = "https://getaronia.com";
const DOCS_ORIGIN = "https://getaronia.com";
const DOCS_HOST = "getaronia.com";
const CONCURRENCY = 6;
const RETRIES = 6;
const SHRINK_FLOOR_PERCENT = 80;
const CONTROL_CHARS = /[\u0000-\u0008\u000B-\u001F\u007F-\u009F]/;

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const pagesDir = path.join(root, "src", "Aronia.Cli", "Docs", "pages");

const args = process.argv.slice(2);
const allowFewerPages = args.includes("--allow-fewer-pages");
const positional = args.filter((arg) => !arg.startsWith("--"));
const unknown = args.filter((arg) => arg.startsWith("--") && arg !== "--allow-fewer-pages");
if (unknown.length > 0) {
  console.error(`Unknown option: ${unknown[0]}`);
  process.exit(1);
}
if (positional.length > 1) {
  console.error("Usage: node scripts/import-docs.mjs [base URL] [--allow-fewer-pages]");
  process.exit(1);
}
const baseArg = (positional[0] ?? DEFAULT_BASE).trim();
if (!/^https?:\/\//i.test(baseArg)) {
  console.error(`The base URL must start with http:// or https://: '${baseArg}'.`);
  process.exit(1);
}
const base = new URL(baseArg.endsWith("/") ? baseArg : `${baseArg}/`);

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

async function fetchText(pathname, { markdown = false } = {}) {
  const url = new URL(pathname, base);
  let lastError;
  for (let attempt = 1; attempt <= RETRIES; attempt++) {
    let response;
    try {
      response = await fetch(url, {
        redirect: "follow",
        headers: {
          accept: "text/plain, text/markdown;q=0.9, */*;q=0.8",
          "user-agent": "aronia-import-docs",
        },
      });
    } catch (error) {
      lastError = new Error(`GET ${url} failed: ${error.message}`);
      if (attempt < RETRIES) {
        await sleep(500 * attempt);
        continue;
      }
      throw lastError;
    }
    if (response.status === 429) {
      lastError = new Error(`GET ${url} was rate limited (HTTP 429) ${attempt} time(s).`);
      if (attempt < RETRIES) {
        const retryAfter = Number(response.headers.get("retry-after"));
        await sleep(Number.isFinite(retryAfter) && retryAfter > 0 ? retryAfter * 1000 : 1000 * attempt);
        continue;
      }
      throw lastError;
    }
    if (!response.ok) {
      throw new Error(`GET ${url} failed: HTTP ${response.status} ${response.statusText}`.trimEnd());
    }
    if (markdown) {
      const contentType = response.headers.get("content-type") ?? "";
      const mediaType = contentType.split(";")[0].trim().toLowerCase();
      if (mediaType !== "text/markdown") {
        throw new Error(`GET ${url} answered with content type '${contentType || "(none)"}', not text/markdown.`);
      }
    }
    return await response.text();
  }
  throw lastError;
}

function isExcluded(pathname) {
  const id = pathname.replace(/\.md$/, "").replace(/\/+$/, "");
  return id === "/docs/compare" || id.startsWith("/docs/compare/")
    || id === "/docs/tags" || id.startsWith("/docs/tags/")
    || id === "/docs/tag" || id.startsWith("/docs/tag/");
}

/** The relative file under pages/, or null when the path isn't a docs page. */
function fileOf(pathname) {
  if (pathname === "/docs" || pathname === "/docs/" || pathname === "/docs.md") {
    return "index.md";
  }
  if (!pathname.startsWith("/docs/")) {
    return null;
  }
  const rest = pathname.slice("/docs/".length);
  if (!rest || rest.endsWith("/")) {
    return null;
  }
  return rest.endsWith(".md") ? rest : `${rest}.md`;
}

function safeRelative(relative) {
  if (!relative || relative.includes("\\") || relative.includes("\0") || path.isAbsolute(relative)) {
    throw new Error(`Refusing an unsafe docs path: '${relative}'.`);
  }
  const segments = relative.split("/");
  for (const segment of segments) {
    if (!segment || segment === "." || segment === ".." || !/^[A-Za-z0-9._-]+$/.test(segment)) {
      throw new Error(`Refusing an unsafe docs path: '${relative}' (bad segment '${segment}').`);
    }
  }
  const full = path.resolve(pagesDir, relative);
  if (!full.startsWith(pagesDir + path.sep)) {
    throw new Error(`Refusing a docs path outside ${pagesDir}: '${relative}'.`);
  }
  return relative;
}

function pageIdOf(relative) {
  return relative === "index.md" ? "index" : relative.slice(0, -".md".length);
}

function canonicalPath(pageId) {
  return pageId === "index" ? "/docs" : `/docs/${pageId}`;
}

function decodePath(pathname) {
  try {
    return decodeURIComponent(pathname);
  } catch {
    return pathname;
  }
}

/** The snapshot page id a URL path names, or null when it isn't one of the imported pages. */
function pageOfPath(pathname, pageIds) {
  const decoded = decodePath(pathname).replace(/\/+$/, "");
  if (decoded === "/docs" || decoded === "/docs.md" || decoded === "/docs/") {
    return pageIds.has("index") ? "index" : null;
  }
  if (!decoded.startsWith("/docs/")) {
    return null;
  }
  const id = decoded.slice("/docs/".length).replace(/\.md$/, "");
  return pageIds.has(id) ? id : null;
}

function stripInlineCode(line, rewrite) {
  let out = "";
  let i = 0;
  while (i < line.length) {
    if (line[i] === "`") {
      let run = 1;
      while (i + run < line.length && line[i + run] === "`") run++;
      const marker = "`".repeat(run);
      const close = line.indexOf(marker, i + run);
      if (close >= 0) {
        out += line.slice(i, close + run);
        i = close + run;
        continue;
      }
    }
    const next = line.indexOf("`", i + 1);
    const end = next < 0 ? line.length : next;
    out += rewrite(line.slice(i, end));
    i = end;
  }
  return out;
}

function rewriteLinksInLine(line, currentPage, pageIds) {
  const rewrite = (text) => {
    let out = "";
    let i = 0;
    while (i < text.length) {
      const at = text.indexOf("](", i);
      if (at < 0) {
        out += text.slice(i);
        break;
      }
      // Find the matching closing parenthesis, balancing nested ones.
      let depth = 1;
      let j = at + 2;
      while (j < text.length && depth > 0) {
        if (text[j] === "(") depth++;
        else if (text[j] === ")") depth--;
        if (depth > 0) j++;
      }
      if (depth !== 0) {
        out += text.slice(i);
        break;
      }
      const inside = text.slice(at + 2, j);
      const rewritten = rewriteDestination(inside, currentPage, pageIds);
      out += text.slice(i, at + 2) + (rewritten ?? inside) + ")";
      i = j + 1;
    }
    return out;
  };
  return stripInlineCode(line, rewrite);
}

function rewriteDestination(inside, currentPage, pageIds) {
  const match = /^(\s*)(\S+)(.*)$/s.exec(inside);
  if (!match) {
    return null;
  }
  const [, lead, destination, tail] = match;
  if (/^[A-Za-z][A-Za-z0-9+.-]*:/.test(destination) && !/^https?:/i.test(destination)) {
    // aronia: links and other application schemes aren't web addresses.
    return null;
  }
  const pageUrl = new URL(canonicalPath(currentPage), DOCS_ORIGIN);
  let url;
  try {
    url = new URL(destination, pageUrl);
  } catch {
    return null;
  }
  if (url.protocol !== "http:" && url.protocol !== "https:") {
    return null;
  }
  const hostAllowed = url.hostname.toLowerCase() === DOCS_HOST
    || url.host.toLowerCase() === base.host.toLowerCase();
  if (!hostAllowed) {
    // Links to other sites stay as they are.
    return null;
  }
  if (destination.startsWith("#")) {
    const target = pageOfPath(url.pathname, pageIds);
    if (target === null) {
      return null;
    }
    return `${lead}${canonicalPath(target)}${url.hash}${tail}`;
  }
  const target = pageOfPath(url.pathname, pageIds);
  if (target !== null) {
    return `${lead}${canonicalPath(target)}${url.hash}${tail}`;
  }
  // Links to getaronia.com (or the base host) outside the import stay absolute on that host.
  return `${lead}${url.href}${tail}`;
}

/** Lines of a block, with fenced code (even inside blockquotes) left alone. */
function rewriteLinks(text, currentPage, pageIds) {
  const lines = text.replace(/\r\n/g, "\n").split("\n");
  const out = [];
  let fence = null;
  for (const line of lines) {
    const inner = line.replace(/^(?: {0,3}> ?)*/, "");
    if (fence) {
      out.push(line);
      if (new RegExp(`^ {0,3}${fence.char}{${fence.length},}\\s*$`).test(inner)) {
        fence = null;
      }
      continue;
    }
    const open = /^ {0,3}(`{3,}|~{3,})/.exec(inner);
    if (open) {
      fence = { char: open[1][0], length: open[1].length };
      out.push(line);
      continue;
    }
    out.push(rewriteLinksInLine(line, currentPage, pageIds));
  }
  return out.join("\n");
}

/** Calls visit with every Markdown link destination outside fences and inline code. */
function forEachLinkDestination(text, visit) {
  const lines = text.split("\n");
  let fence = null;
  for (const line of lines) {
    const inner = line.replace(/^(?: {0,3}> ?)*/, "");
    if (fence) {
      if (new RegExp(`^ {0,3}${fence.char}{${fence.length},}\\s*$`).test(inner)) {
        fence = null;
      }
      continue;
    }
    const open = /^ {0,3}(`{3,}|~{3,})/.exec(inner);
    if (open) {
      fence = { char: open[1][0], length: open[1].length };
      continue;
    }
    let i = 0;
    while (i < line.length) {
      if (line[i] === "`") {
        let run = 1;
        while (i + run < line.length && line[i + run] === "`") run++;
        const marker = "`".repeat(run);
        const close = line.indexOf(marker, i + run);
        if (close >= 0) {
          i = close + run;
          continue;
        }
      }
      const at = line.indexOf("](", i);
      if (at < 0) {
        break;
      }
      let depth = 1;
      let j = at + 2;
      while (j < line.length && depth > 0) {
        if (line[j] === "(") depth++;
        else if (line[j] === ")") depth--;
        if (depth > 0) j++;
      }
      if (depth !== 0) {
        break;
      }
      const inside = line.slice(at + 2, j);
      const match = /^(\s*)(\S+)(.*)$/s.exec(inside);
      if (match) {
        visit(match[2]);
      }
      i = j + 1;
    }
  }
}

function checkStoredLinks(relative, markdown) {
  if (base.hostname.toLowerCase() === DOCS_HOST) {
    return;
  }
  forEachLinkDestination(markdown, (destination) => {
    if (/^[A-Za-z][A-Za-z0-9+.-]*:/.test(destination) && !/^https?:/i.test(destination)) {
      return;
    }
    let url;
    try {
      url = new URL(destination, new URL("/docs", DOCS_ORIGIN));
    } catch {
      return;
    }
    if (url.host.toLowerCase() === base.host.toLowerCase()) {
      throw new Error(`Stored page ${relative} has a link to the import host ${base.host}: '${destination}'. Links must resolve against ${DOCS_ORIGIN}; fix the page or import from a site without that link.`);
    }
  });
}

function validatePage(relative, pathname, text) {
  if (!text.startsWith("# ")) {
    throw new Error(`GET ${new URL(pathname, base)} did not return a Markdown page: ${relative} must start with '# '.`);
  }
  const bad = CONTROL_CHARS.exec(text);
  if (bad) {
    const code = bad[0].codePointAt(0).toString(16).toUpperCase().padStart(4, "0");
    throw new Error(`GET ${new URL(pathname, base)} returned a control character (U+${code}) in ${relative}.`);
  }
}

function listFiles(folder) {
  const files = [];
  const walk = (dir) => {
    for (const item of readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, item.name);
      if (item.isDirectory()) walk(full);
      else files.push(full);
    }
  };
  walk(folder);
  return files;
}

function countSnapshotPages() {
  try {
    return listFiles(pagesDir).filter((file) => file.endsWith(".md")).length;
  } catch {
    return 0;
  }
}

function checkPathConflicts(relatives) {
  const files = new Set(relatives);
  for (const relative of relatives) {
    const segments = relative.split("/");
    for (let i = 1; i < segments.length; i++) {
      const parent = segments.slice(0, i).join("/");
      if (files.has(parent)) {
        throw new Error(`Docs page path conflict: '${parent}' is both a page and a folder of '${relative}'. Rename one of them on the website.`);
      }
    }
  }
}

async function main() {
  const llms = await fetchText("/llms.txt");
  const pages = new Map();
  const link = /\[[^\]]*\]\(([^)\s]+)\)/g;
  for (const line of llms.split("\n")) {
    for (const match of line.matchAll(link)) {
      const rawPath = match[1].split(/[?#]/)[0];
      let decodedRaw;
      try {
        decodedRaw = decodeURIComponent(rawPath);
      } catch {
        decodedRaw = rawPath;
      }
      if (decodedRaw.split("/").includes("..")) {
        throw new Error(`Refusing a docs link whose path leaves /docs: '${match[1]}'.`);
      }
      let url;
      try {
        url = new URL(match[1], base);
      } catch {
        continue;
      }
      if (url.protocol !== "http:" && url.protocol !== "https:") {
        continue;
      }
      const pathname = decodePath(url.pathname);
      const clean = pathname === "/docs/" ? "/docs" : pathname.replace(/\/+$/, "");
      if (!clean.startsWith("/docs") || isExcluded(clean)) {
        continue;
      }
      const relative = fileOf(clean);
      if (!relative) {
        continue;
      }
      safeRelative(relative);
      const fetchPath = clean === "/docs" ? "/docs.md" : clean.endsWith(".md") ? clean : `${clean}.md`;
      if (!pages.has(relative)) {
        pages.set(relative, fetchPath);
      }
    }
  }
  if (!pages.has("index.md")) {
    throw new Error(`${base}llms.txt lists no docs index (/docs.md).`);
  }
  const existing = countSnapshotPages();
  if (!allowFewerPages && existing > 0 && pages.size * 100 < existing * SHRINK_FLOOR_PERCENT) {
    throw new Error(`Only ${pages.size} docs page(s) listed at ${base}llms.txt, less than ${SHRINK_FLOOR_PERCENT}% of the ${existing} page(s) in the committed snapshot: refusing to replace it. Pass --allow-fewer-pages to allow this.`);
  }
  const pageIds = new Set([...pages.keys()].map(pageIdOf));
  const entries = [...pages.entries()].sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0));
  const fetched = new Map();
  let next = 0;
  let firstError = null;
  async function worker() {
    while (firstError === null) {
      const index = next++;
      if (index >= entries.length) return;
      const [relative, pathname] = entries[index];
      try {
        const text = (await fetchText(pathname, { markdown: true })).replace(/\r\n/g, "\n");
        if (!text.trim()) {
          throw new Error(`GET ${new URL(pathname, base)} answered with an empty page.`);
        }
        validatePage(relative, pathname, text);
        fetched.set(relative, text);
      } catch (error) {
        firstError ??= error;
      }
    }
  }
  await Promise.all(Array.from({ length: Math.min(CONCURRENCY, entries.length) }, () => worker()));
  if (firstError !== null) {
    throw firstError;
  }

  // Everything was fetched: rewrite and validate before touching the existing snapshot.
  const final = new Map();
  for (const [relative] of entries) {
    const id = pageIdOf(relative);
    const rewritten = rewriteLinks(fetched.get(relative), id, pageIds).replace(/\n*$/, "\n");
    checkStoredLinks(relative, rewritten);
    final.set(relative, rewritten);
  }
  checkPathConflicts([...final.keys()]);

  mkdirSync(pagesDir, { recursive: true });
  const written = new Set([...final.keys()].map((relative) => path.resolve(pagesDir, relative)));
  for (const file of listFiles(pagesDir)) {
    if (!written.has(path.resolve(file))) {
      rmSync(file, { force: true });
    }
  }
  const removeEmpty = (dir) => {
    for (const item of readdirSync(dir, { withFileTypes: true })) {
      if (item.isDirectory()) removeEmpty(path.join(dir, item.name));
    }
    if (dir !== pagesDir && readdirSync(dir).length === 0) rmdirSync(dir);
  };
  removeEmpty(pagesDir);
  let changed = 0;
  for (const relative of [...final.keys()].sort()) {
    const full = path.resolve(pagesDir, relative);
    const text = final.get(relative);
    const exists = (() => {
      try {
        return readFileSync(full, "utf8");
      } catch {
        return null;
      }
    })();
    if (exists !== text) {
      mkdirSync(path.dirname(full), { recursive: true });
      writeFileSync(full, text, "utf8");
      changed++;
    }
  }
  console.log(`${final.size} docs page(s) from ${base.href} in ${path.relative(root, pagesDir)} (${changed} written).`);
}

try {
  await main();
} catch (error) {
  console.error(`import-docs: ${error.message}`);
  process.exit(1);
}
