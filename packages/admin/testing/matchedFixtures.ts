// The small matched list the admin tests and stories use: a localized form whose inputs are the same in every
// language, each with its own label (and an invariant name). Its host answers the Authoring API as the core does for
// the parts the admin reads: reads per language, writes that carry item changes to the other languages, per-language
// publish dry runs and validation. Never imported by the app.
import type { JsonValue } from "@aronia-cms/client";
import { applyAsPatch, type Change, type ListOp } from "../src/model/patch.js";
import { isObject, type JsonObject } from "../src/model/diff.js";
import { accessOf, type Answer, type Call, type Handler, type Json } from "./fakeHost.js";

const BASE = "/api/authoring/v1";

export const matchedIds = {
  form: "0195f3b0-0000-7000-8000-0000000f0001",
} as const;

const inputField = (extra: { [key: string]: Json } = {}): Json => ({
  key: "label",
  kind: "text",
  label: "Label",
  required: true,
  nullable: true,
  ...extra,
});

export const matchedManifest: Json = {
  types: [
    {
      key: "form",
      kind: "entry",
      name: "Form",
      label: "Form",
      localized: true,
      titleField: "title",
      fields: [
        { key: "title", kind: "text", label: "Title", required: true, localized: true, nullable: false },
        { key: "inputs", kind: "components", label: "Inputs", localized: true, matched: true, default: [], components: ["formInput"] },
      ],
    },
    {
      key: "formInput",
      kind: "component",
      name: "Input",
      label: "Input",
      fields: [
        inputField(),
        { key: "name", kind: "text", label: "Name", matchedInvariant: true, nullable: true },
        { key: "options", kind: "components", label: "Options", default: [], components: ["formOption"] },
      ],
    },
    {
      key: "formOption",
      kind: "component",
      name: "Option",
      label: "Option",
      fields: [
        { key: "value", kind: "text", label: "Value", matchedInvariant: true, nullable: true },
        { key: "text", kind: "text", label: "Text", nullable: true },
      ],
    },
  ],
  objects: [],
  enums: [],
  labels: {
    nb: {
      form: "Skjema",
      "form.title": "Tittel",
      "form.inputs": "Felt",
      formInput: "Felt",
      "formInput.label": "Etikett",
      "formInput.name": "Navn",
      "formInput.options": "Valg",
      formOption: "Valg",
      "formOption.value": "Verdi",
      "formOption.text": "Tekst",
    },
  },
};

const LABELS: { [locale: string]: [string, string] } = {
  en: ["Your name", "Your email"],
  nb: ["Ditt navn", "Din e-post"],
  sv: ["Ditt namn", "Din e-post"],
};
const TITLES: { [locale: string]: string } = { en: "Contact form", nb: "Kontaktskjema", sv: "Kontaktformulär" };

const clone = <T extends JsonValue>(value: T): T => JSON.parse(JSON.stringify(value)) as T;

export function matchedFields(locale: string, missing = false): JsonObject {
  const [first, second] = LABELS[locale] ?? [`Name ${locale}`, `Email ${locale}`];
  return {
    title: TITLES[locale] ?? `Form ${locale}`,
    inputs: [
      { key: "a1", type: "formInput", sys: { ref: null }, fields: { label: first, name: "name", options: [] } },
      { key: "a2", type: "formInput", sys: { ref: null }, fields: { label: missing ? null : (second ?? ""), name: "email", options: [] } },
    ],
  };
}

/** The world a matched form lives in: its drafts by language, what is published, and its host's answers. */
export interface MatchedWorld {
  locales: string[];
  fields: { [locale: string]: JsonObject };
  revision: number;
  /** sys.rights as the core gives it to a grant limited to some languages (undefined: unlimited). */
  rights?: { variant: string[]; invariant: string[] };
  /** The form is a page with a route of its own, so the editor shows its preview. */
  page?: boolean;
  /** makes a dry run hold before answering, for tests that check what is shown meanwhile */
  held?: (call: Call) => Promise<void> | undefined;
}

export function matchedWorld(options: { locales?: string[]; missing?: string[]; rights?: { variant: string[]; invariant: string[] }; fields?: { [locale: string]: JsonObject }; page?: boolean } = {}): MatchedWorld {
  const locales = options.locales ?? ["en", "nb"];
  const fields: { [locale: string]: JsonObject } = {};
  for (const locale of locales) {
    fields[locale] = options.fields?.[locale] ?? matchedFields(locale, (options.missing ?? []).includes(locale));
  }
  return { locales, fields, revision: 3, ...(options.rights ? { rights: options.rights } : {}), ...(options.page ? { page: true } : {}) };
}

/** The manifest with the form as a page, for tests of the preview beside the form. */
export function matchedManifestFor(world: MatchedWorld): Json {
  if (!world.page) return matchedManifest;
  const copy = JSON.parse(JSON.stringify(matchedManifest)) as { types: { key: string; [key: string]: JsonValue }[] };
  for (const type of copy.types) if (type.key === "form") type["route"] = { pattern: "/forms/{slug}" };
  return copy as unknown as Json;
}

const operations = [
  "access.mine",
  "schema.get",
  "sites.list",
  "entries.find",
  "entries.get",
  "entries.update",
  "entries.addLocale",
  "entries.publish",
  "entries.validate",
  "entries.diff",
  "entries.events",
  "entries.versions",
  "entries.getVersion",
  "entries.whereUsed",
  "entries.create",
  "drafts.lease",
  "drafts.releaseLease",
  "drafts.list",
  "drafts.checkpoint",
  "drafts.discard",
  "drafts.resolveConflicts",
  "changesets.get",
  "changesets.list",
  "changesets.validate",
  "changesets.removeEntry",
  "changesets.publish",
  "changesets.diff",
  "preview.createToken",
  "uploads.create",
];

const ago = (minutes: number) => new Date(Date.parse("2026-11-29T10:00:00Z") - minutes * 60_000).toISOString();

const isMissing = (fields: JsonObject): boolean => {
  const inputs = Array.isArray(fields["inputs"]) ? fields["inputs"] : [];
  return inputs.some((item) => {
    if (!isObject(item)) return false;
    const inner = isObject(item["fields"]) ? item["fields"] : {};
    return typeof inner["label"] !== "string" || inner["label"].trim().length === 0;
  });
};

const missingErrors = (world: MatchedWorld, locale: string): Json[] => {
  const fields = world.fields[locale] ?? {};
  const inputs = Array.isArray(fields["inputs"]) ? fields["inputs"] : [];
  const errors: Json[] = [];
  inputs.forEach((item, index) => {
    if (!isObject(item)) return;
    const inner = isObject(item["fields"]) ? item["fields"] : {};
    if (typeof inner["label"] !== "string" || inner["label"].trim().length === 0) {
      errors.push({
        pointer: `/fields/inputs/${index}/fields/label`,
        code: "requiredMissing",
        message: `'label' is required to publish in '${locale}'`,
        entry: matchedIds.form,
        locale,
      });
    }
  });
  return errors;
};

function carry(world: MatchedWorld, writer: string, before: JsonObject, after: JsonObject): string[] {
  const inputs = Array.isArray(after["inputs"]) ? after["inputs"] : [];
  const shape = (fields: JsonObject) =>
    JSON.stringify(
      (Array.isArray(fields["inputs"]) ? fields["inputs"] : []).map((item) =>
        isObject(item) ? [item["key"], item["type"], isObject(item["fields"]) ? item["fields"]["name"] ?? null : null] : null,
      ),
    );
  if (shape(before) === shape(after)) return [];
  const changed: string[] = [];
  for (const locale of world.locales) {
    if (locale === writer) continue;
    const other = world.fields[locale] ?? {};
    const previous = Array.isArray(other["inputs"]) ? other["inputs"] : [];
    const nextInputs = inputs.map((item) => {
      if (!isObject(item)) return item;
      const key = item["key"] ?? null;
      const found = previous.find((old) => isObject(old) && old["key"] === key);
      const inner = isObject(item["fields"]) ? item["fields"] : {};
      if (found !== undefined && isObject(found)) {
        const oldFields = isObject(found["fields"]) ? found["fields"] : {};
        return { ...clone(found), key, type: item["type"] ?? null, fields: { ...oldFields, ...(inner["name"] !== undefined ? { name: clone(inner["name"]!) } : {}) } };
      }
      return {
        key,
        type: item["type"] ?? null,
        fields: {
          label: null,
          ...(inner["name"] !== undefined ? { name: clone(inner["name"]!) } : {}),
          options: [],
        },
      };
    });
    world.fields[locale] = { ...other, inputs: nextInputs as Json[] };
    changed.push(locale);
  }
  return changed;
}

/** A host answered as the core answers for one matched form. */
export function matchedHost(world: MatchedWorld, extra?: Handler): Handler {
  let leases = false;
  const entry = (locale: string): Json => ({
    id: matchedIds.form,
    type: "form",
    locale,
    sys: {
      site: "main",
      version: null,
      revision: world.revision,
      status: "changed",
      title: typeof world.fields[locale]?.["title"] === "string" ? (world.fields[locale]!["title"] as string) : null,
      url: world.page ? `/forms/contact-${locale}` : null,
      locales: world.locales,
      createdAt: ago(9000),
      updatedAt: ago(5),
      publishedAt: ago(9000),
      firstPublishedAt: ago(9000),
      parent: null,
      leases: [],
      ...(world.rights ? { rights: world.rights } : {}),
    },
    fields: clone(world.fields[locale] ?? {}),
  });
  const problem = (status: number, code: string, reason: string, detail: string, hint: string, extraBody: { [key: string]: Json } = {}): Answer => ({
    status,
    body: { type: "about:blank", title: "Refused", status, code, reason, detail, hint, ...extraBody },
  });
  const handler: Handler = async (call: Call): Promise<Answer> => {
    const more = extra ? await extra(call) : undefined;
    if (more) return more;
    const url = new URL(call.path, "https://cms.example.com");
    const path = url.pathname.slice(BASE.length);
    const dry = url.searchParams.get("dryRun") === "true";
    const body = (call.body ?? {}) as { [key: string]: Json };
    if (path === "/access")
      return {
        status: 200,
        body: accessOf({ operations, sites: [{ site: "main", types: [] }] }),
      };
    if (path === "/schema") return { status: 200, body: { hash: "h", applied: true, appliedHash: "h", manifest: matchedManifestFor(world) } };
    if (path === "/sites")
      return { status: 200, body: { items: [{ id: "main", locales: world.locales, defaultLocale: world.locales[0] ?? "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Library", labels: {} }] } };
    if (path === `/entries/${matchedIds.form}` && call.method === "GET") {
      const locale = url.searchParams.get("locale") ?? world.locales[0]!;
      if (!world.locales.includes(locale)) return problem(404, "not_found", "entryNotFound", "No entry has that id here.", "Check the id.");
      return { status: 200, body: entry(locale) };
    }
    if (path === `/entries/${matchedIds.form}` && call.method === "PATCH") {
      const locale = typeof body["locale"] === "string" ? body["locale"] : world.locales[0]!;
      const before = clone(world.fields[locale] ?? {});
      const changes: Change[] = [
        ...Object.entries(isObject(body["set"]) ? (body["set"] as JsonObject) : {}).map(([at, value]): Change => ({ kind: "set", path: at, value, base: undefined })),
        ...((Array.isArray(body["unset"]) ? body["unset"] : []) as string[]).map((at): Change => ({ kind: "unset", path: at, value: null, base: undefined })),
        ...((Array.isArray(body["ops"]) ? body["ops"] : []) as ListOp[]).map((op): Change => ({ kind: "op", op })),
      ];
      const after = applyAsPatch(before, changes);
      world.fields[locale] = after;
      const carried = carry(world, locale, before, after);
      const structural = JSON.stringify(before["inputs"] ?? null) !== JSON.stringify(after["inputs"] ?? null);
      if (structural || carried.length > 0) world.revision += 1;
      const otherLocales = carried.map((at) => ({ locale: at, revision: world.revision, changedFields: ["inputs"] }));
      return {
        status: 200,
        body: {
          entry: entry(locale),
          draft: { revision: world.revision, changedFields: ["inputs"], conflicts: [] },
          changes: [{ path: "inputs", before: before["inputs"] ?? null, after: after["inputs"] ?? null }],
          warnings: [],
          otherLocales,
          links: { preview: null, admin: null, live: null },
          undo: null,
          unchanged: false,
          dryRun: dry,
        },
      };
    }
    if (path === `/entries/${matchedIds.form}/validate`) {
      const all = world.locales.flatMap((locale) => missingErrors(world, locale));
      if (all.length === 0) return { status: 200, body: { valid: true, problem: null, problems: [], problemCount: 0, warnings: [] } };
      const first = {
        code: "validation",
        reason: "requiredMissing",
        title: "The entry can't be published",
        detail: "A required field is empty.",
        hint: "Fill it in, then publish again.",
        fix: null,
        errors: all,
      };
      return { status: 200, body: { valid: false, problem: first, problems: [{ entry: matchedIds.form, problem: first }], problemCount: 1, warnings: [] } };
    }
    if (path === `/entries/${matchedIds.form}/publish`) {
      const wanted = Array.isArray(body["locales"]) ? (body["locales"] as string[]) : world.locales;
      const errors = wanted.flatMap((locale) => missingErrors(world, locale));
      if (errors.length > 0) {
        return problem(422, "validation", "requiredMissing", "The entry can't be published", "Fill in the fields, then publish again.", {
          errors,
          fix: null,
        });
      }
      return {
        status: 200,
        headers: dry ? { "aronia-confirm-token": "ct_publish" } : {},
        body: {
          entry: entry(wanted[0] ?? world.locales[0]!),
          draft: null,
          changes: [{ path: "inputs", before: null, after: null }],
          sideEffects: [],
          warnings: [],
          links: { preview: null, admin: null, live: null },
          undo: null,
          published: { version: "v2", number: 2, routes: [], parts: wanted.map((locale) => ({ locale, version: "v2", number: 2 })), locales: wanted },
          unchanged: false,
          dryRun: dry,
        },
      };
    }
    if (path === `/entries/${matchedIds.form}/diff`) return { status: 200, body: { entry: matchedIds.form, type: "form", from: "published", to: "draft", parts: [] } };
    if (path === `/entries/${matchedIds.form}/events`) return { status: 200, body: { items: [], next: null } };
    if (path === `/entries/${matchedIds.form}/versions`) return { status: 200, body: { items: [], next: null } };
    if (path === `/entries/${matchedIds.form}/whereUsed`) return { status: 200, body: { items: [], next: null } };
    if (path === `/entries/${matchedIds.form}/drafts`) return { status: 200, body: { entry: matchedIds.form, items: [] } };
    if (path === `/entries/${matchedIds.form}/leases`) {
      if (call.method === "POST") {
        leases = true;
        return { status: 200, body: { entry: matchedIds.form, locale: body["locale"] ?? "en", changeset: null, held: true, lease: null, takenOver: false, renewAfter: 30 } };
      }
      return { status: 200, body: { entry: matchedIds.form, locale: "en", changeset: null, held: leases, lease: null, takenOver: false, renewAfter: 30 } };
    }
    if (path.endsWith("/leases/release")) {
      leases = false;
      return { status: 200, body: { released: true } };
    }
    if (path.endsWith("/checkpoints")) return { status: 201, body: { versions: [], dryRun: dry } };
    if (path === "/entries") return { status: 200, body: { items: [], next: null } };
    if (path === "/preview-tokens") return { status: 201, body: { token: { id: "t1", kind: "preview", name: "Preview", display: "arp_abc…", user: null, client: null, agent: false, scopes: [], roles: [], site: "main", createdAt: ago(1), expiresAt: ago(-15), lastUsedAt: null, revokedAt: null }, secret: "arp_storybook" } };
    if (path.startsWith("/changesets/") && call.method === "GET") return { status: 200, body: { id: "cs", title: "Spring request", state: "open", entries: [], conflicts: 0, review: { requested: null, approvals: [], rejected: null, approved: false, approvalStale: false, approvalPath: "", history: [], authors: [] } } };
    if (path === "/changesets") return { status: 200, body: { items: [], next: null } };
    return undefined;
  };
  return handler;
}
