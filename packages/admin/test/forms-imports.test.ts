// The Forms section reaches into nothing of the admin: every product file under src/pages/forms and src/model/forms.ts
// imports only @aronia-cms/admin-extensions, react, @tanstack/react-query and each other.
import { existsSync, readFileSync, readdirSync, statSync } from "node:fs";
import { dirname, join, relative, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";
import { expect, it } from "vitest";

const src = join(dirname(fileURLToPath(import.meta.url)), "..", "src");
const formsDir = join(src, "pages", "forms");
const modelFile = join(src, "model", "forms.ts");

function files(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const path = join(dir, name);
    return statSync(path).isDirectory() ? files(path) : [path];
  });
}

const formsFiles = [...files(formsDir).filter((f) => /\.(ts|tsx)$/.test(f) && !f.endsWith(".stories.tsx")), modelFile];

function importsOf(file: string): string[] {
  const text = readFileSync(file, "utf8");
  return [
    ...[...text.matchAll(/\bfrom\s+["']([^"']+)["']/g)].map((m) => m[1]!),
    ...[...text.matchAll(/\bimport\s*["']([^"']+)["']/g)].map((m) => m[1]!),
    ...[...text.matchAll(/\bimport\(\s*["']([^"']+)["']\s*\)/g)].map((m) => m[1]!),
  ];
}

function isFormsFile(from: string, specifier: string): boolean {
  const base = resolve(dirname(from), specifier);
  const candidates = base.endsWith(".js") ? [`${base.slice(0, -3)}.ts`, `${base.slice(0, -3)}.tsx`, base] : [base];
  return candidates.some((candidate) =>
    existsSync(candidate) && (candidate === modelFile || candidate.startsWith(`${formsDir}${sep}`)),
  );
}

const allowed = new Set(["@aronia-cms/admin-extensions", "react", "@tanstack/react-query"]);

it("finds the Forms section's files", () => {
  const names = formsFiles.map((f) => relative(src, f));
  expect(names).toContain(join("pages", "forms", "FormsSection.tsx"));
  expect(names).toContain(join("pages", "forms", "FormPage.tsx"));
  expect(names).toContain(join("pages", "forms", "FormsList.tsx"));
  expect(names).toContain(join("pages", "forms", "SubmissionDetail.tsx"));
  expect(names).toContain(join("pages", "forms", "DeleteSubmissionDialog.tsx"));
  expect(names).toContain(join("model", "forms.ts"));
});

it("imports only the public extension API, react, react query and itself", () => {
  const wrong: string[] = [];
  for (const file of formsFiles) {
    for (const specifier of importsOf(file)) {
      if (allowed.has(specifier)) continue;
      if (specifier.startsWith(".") && isFormsFile(file, specifier)) continue;
      wrong.push(`${relative(src, file)}: ${specifier}`);
    }
  }
  expect(wrong).toEqual([]);
});
