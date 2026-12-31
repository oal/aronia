// The demonstration's content (made up, as everything in demo/): a small travel journal with one article, "A weekend in
// Bergen", by Ingrid Berg. Its English draft is in Ingrid's changeset "Spring issue"; Claude drafted the Norwegian
// variant in a changeset of its own and asked Ingrid to review it. Never imported by the app.
import type { Json } from "../testing/fakeHost.js";

export type Fields = { [key: string]: Json };
export type Actor = { kind: "user" | "service"; id: string; client: string | null; name: string };

export const SITE = "journal";

export const ids = {
  article: "0195f3b0-0000-7000-8000-00000000b001",
  ingrid: "0195f3b0-0000-7000-8000-00000000b002",
  springIssue: "0195f3b0-1a2b-7c3d-8e4f-00000000d001",
  claude: "0195f3b0-1a2b-7c3d-8e4f-00000000d002",
} as const;

/** The person signed in: Ingrid, who writes for the journal and reviews what Claude drafts. */
export const ingrid: Actor = { kind: "user", id: "ingrid@example.com", client: null, name: "Ingrid Berg" };
/** A colleague, with an unpublished edit of their own. */
export const nora: Actor = { kind: "user", id: "nora@example.com", client: null, name: "Nora Berg" };
/** Claude, as a service client of its own: its changeset is "Claude's changes". */
export const claude: Actor = { kind: "service", id: "service:claude", client: "Claude", name: "Claude" };

/** The journal's model: articles (a page each, at /journal/{slug}, in English and Norwegian) and their authors. */
export const manifest: Json = {
  types: [
    {
      key: "article",
      kind: "page",
      name: "Article",
      label: "Article",
      localized: true,
      titleField: "heading",
      // Opens in write mode (`[WriteMode]`): the article as one document, its author a chip under the heading.
      writeMode: true,
      route: { pattern: "/journal/{slug}", tree: false },
      fields: [
        { key: "slug", kind: "slug", builtIn: true, required: true, nullable: false, localized: true },
        { key: "heading", kind: "text", label: "Heading", description: "Shown at the top of the article and in listings.", placeholder: "Give it a heading", required: true, localized: true, constraints: { maxLength: 120 } },
        { key: "summary", kind: "text", label: "Summary", description: "One or two sentences under the heading.", placeholder: "Say what it's about in a sentence or two", multiLine: true, nullable: true, localized: true, constraints: { maxLength: 300 } },
        { key: "author", kind: "ref", targets: ["author"], label: "Author", nullable: true, group: "Details" },
        { key: "body", kind: "richText", label: "Text", placeholder: "Start writing, or type / to insert and @ to link an entry", localized: true },
      ],
    },
    { key: "author", kind: "entry", name: "Author", label: "Author", titleField: "name", fields: [{ key: "name", kind: "text", label: "Name", required: true }] },
    {
      key: "image",
      kind: "asset",
      name: "Image",
      label: "Image",
      assetKind: "image",
      titleField: "alt",
      fields: [
        { key: "alt", kind: "text", label: "Alt text", description: "What the picture shows, for those who can't see it.", nullable: true, constraints: { maxLength: 200 } },
        { key: "decorative", kind: "boolean", label: "Decorative", description: "The picture is only decoration, so it needs no alt text." },
        { key: "blob", kind: "blob", label: "File", required: true },
      ],
    },
    {
      key: "document",
      kind: "asset",
      name: "Document",
      label: "Document",
      assetKind: "file",
      titleField: "title",
      fields: [
        { key: "title", kind: "text", label: "Title", nullable: true },
        { key: "blob", kind: "blob", label: "File", required: true },
      ],
    },
  ],
  objects: [],
  enums: [],
  labels: {
    nb: {
      "article.heading:placeholder": "Gi den en overskrift",
      "article.summary:placeholder": "Si hva den handler om, i en setning eller to",
      "article.body:placeholder": "Begynn å skrive, eller skriv / for å sette inn og @ for å lenke til en oppføring",
      "group:Details": "Detaljer",
      image: "Bilde",
      document: "Dokument",
      "image.alt": "Alternativ tekst",
      "image.decorative": "Dekorativt bilde",
    },
  },
};

const doc = (...content: Json[]): Json => ({ type: "doc", attrs: { schemaVersion: 1 }, content });
const para = (...content: Json[]): Json => ({ type: "paragraph", content });
const heading = (text: string): Json => ({ type: "heading", attrs: { level: 2 }, content: [txt(text)] });
const txt = (value: string, marks?: Json[]): Json => (marks ? { type: "text", text: value, marks } : { type: "text", text: value });

export const authorRef: Json = { id: ids.ingrid, type: "author", sys: { title: "Ingrid Berg" } };

const bryggenLink: Json = { type: "link", attrs: { kind: "external", href: "https://example.org/bryggen", title: "Bryggen", newTab: true } };
const walk = para(txt("Bergen is a city you walk. Start at "), txt("Bryggen", [bryggenLink]), txt(" early, before the cruise ships, and follow the wharf round to the fish market."));
const floyen = para(
  txt("Take the funicular up Fløyen, then walk down through the woods. On a clear day you see the whole harbour; on a wet one, the café at the top is "),
  txt("warm", [{ type: "italic" }]),
  txt("."),
);
const rain = para(txt("Pack a rain jacket", [{ type: "bold" }]), txt(" whatever the forecast says. Locals will tell you there is no bad weather, only the wrong clothes."));

/** The English article as published (before the Spring issue's edits). */
export const publishedEn: Fields = {
  slug: "a-weekend-in-bergen",
  heading: "A weekend in Bergen",
  summary: "Three days in Bergen, in any weather.",
  author: authorRef,
  body: doc(walk, heading("Day one: Fløyen"), floyen),
};

/** The English draft in "Spring issue": a new summary and one more paragraph. */
export const springIssueEn: Fields = {
  ...publishedEn,
  summary: "Three days, two mountains and the fish market, in any weather.",
  body: doc(walk, heading("Day one: Fløyen"), floyen, rain),
};

/** The Norwegian variant Claude drafted in its changeset. */
export const claudeNb: Fields = {
  slug: "en-helg-i-bergen",
  heading: "En helg i Bergen",
  summary: "Tre dager, to fjell og Fisketorget, i all slags vær.",
  author: authorRef,
  body: doc(
    para(txt("Bergen er en by du går i. Start på "), txt("Bryggen", [bryggenLink]), txt(" tidlig, før cruiseskipene, og følg kaia rundt til Fisketorget.")),
    heading("Dag én: Fløyen"),
    para(txt("Ta Fløibanen opp, og gå ned gjennom skogen. En klar dag ser du hele havnen; en våt dag er kafeen på toppen varm.")),
  ),
};

/** The article's address in a locale (the site's default, English, has no prefix). */
export function urlOf(locale: string, slug: string): string {
  return locale === "en" ? `/journal/${slug}` : `/${locale}/journal/${slug}`;
}
