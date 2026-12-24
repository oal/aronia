import type { Meta, StoryObj } from "@storybook/react-vite";
import type { JsonValue } from "@aronia-cms/client";
import type { Answer, Call } from "../../testing/fakeHost.js";
import { manifest, pictures } from "../../testing/fixtures.js";
import { useI18n } from "../i18n/i18n.js";
import { groupChanges, type Change } from "../model/diff.js";
import { readForm } from "../model/form.js";
import { FieldChanges, FieldValue, type Titles } from "./FieldDiff.js";

const doc = (...paragraphs: (string | JsonValue)[]): JsonValue => ({
  type: "doc",
  attrs: { schemaVersion: 1 },
  content: paragraphs.map((p) => (typeof p === "string" ? { type: "paragraph", content: [{ type: "text", text: p }] } : p)),
});

/** A paragraph of texts and links (`[text, address]`). */
const paragraph = (...pieces: (string | [text: string, href: string])[]): JsonValue => ({
  type: "paragraph",
  content: pieces.map((piece) => (typeof piece === "string" ? { type: "text", text: piece } : { type: "text", text: piece[0], marks: [{ type: "link", attrs: { kind: "external", href: piece[1] } }] })),
});

const quote: JsonValue = { type: "component", attrs: { key: "q1", componentType: "quote", fields: { text: "Plant in April, and the courtyard is green by June.", by: "Ingrid Berg" } } };

const cell = (text: string, header = false): JsonValue => ({ type: header ? "tableHeader" : "tableCell", content: [{ type: "paragraph", content: [{ type: "text", text }] }] });
const table = (...rows: string[][]): JsonValue => ({ type: "table", content: rows.map((row, i) => ({ type: "tableRow", content: row.map((text) => cell(text, i === 0)) })) });

const BLOSSOM = "0195f3b0-0000-7000-8000-00000000d001";
const OAK = "0195f3b0-0000-7000-8000-00000000d002";

const titles: Titles = new Map([
  [BLOSSOM, { title: "Apple trees in bloom", type: "image" }],
  [OAK, { title: "The old oak in the courtyard", type: "image" }],
  ["0195f3b0-0000-7000-8000-0000000000a2", { title: "Ingrid Berg", type: "author" }],
  ["0195f3b0-0000-7000-8000-000000000101", { title: "Per Hansen", type: "author" }],
]);

/** The examples: one field's change each, as changesets.diff gives it. */
const examples: { [name: string]: Change[] } = {
  text: [{ path: "summary", before: "Bring your questions about spring planting: our gardener answers them over coffee.", after: "Bring your questions about spring planting: our gardener answers them over coffee in the courtyard." }],
  added: [{ path: "place", before: null, after: "The courtyard, by the reading room" }],
  richText: [
    {
      path: "body",
      before: doc("Bring your questions and a cutting or two. The talk is free.", "Read about our opening hours before you come."),
      after: doc("Bring your questions and a cutting or two. The talk is free, and there is coffee from half past five.", quote, "Read about our opening hours before you come."),
    },
  ],
  // A longer text with one paragraph edited and one sentence added: the edit word by word, the rest collapsed.
  richTextEdits: [
    {
      path: "body",
      before: doc(
        "The library's courtyard opens for the season on the first Saturday of May.",
        "Our gardener will show how the beds were planned, which plants came from the old orchard, and how to take cuttings at home.",
        "Bring your questions and a cutting or two.",
        "Read about our opening hours before you come.",
      ),
      after: doc(
        "The library's courtyard opens for the season on the first Saturday of May.",
        "Our gardener will show how the new beds were planned, which plants came from the old apple orchard, and how to take cuttings at home.",
        "Bring your questions and a cutting or two.",
        "Read about our opening hours before you come.",
        "The talk is in Norwegian, with questions in English welcome.",
      ),
    },
  ],
  // Links changed, added and removed, with the words around them as they were: each says where it goes.
  richTextLinks: [
    {
      path: "body",
      before: doc(
        paragraph("Sign up on ", ["the events page", "https://events.example.org/garden-talk"], " before Friday, or call the desk."),
        paragraph("The talk is free. Our gardener has written ", ["a guide to cuttings", "https://example.org/cuttings"], " to read at home."),
        paragraph("Bring a friend, and ask about the summer programme."),
      ),
      after: doc(
        paragraph("Sign up on ", ["the events page", "https://tickets.example.net/garden-talk"], " before Friday, or call the desk."),
        paragraph("The talk is free. Our gardener has written ", ["a short guide to cuttings", "https://example.org/cuttings"], " to read at home."),
        paragraph("Bring a friend, and ask about ", ["the summer programme", "https://example.org/summer"], "."),
      ),
    },
  ],
  table: [
    {
      path: "body",
      before: doc(table(["Task", "Owner", "When"], ["Plant the beds", "Ingrid", "April"], ["Water the seedlings", "Per", "May"], ["Collect cuttings", "Ingrid", "June"])),
      after: doc(table(["Task", "Owner", "When"], ["Plant the beds", "Ingrid", "Early April"], ["Water the seedlings", "Per", "May"], ["Collect cuttings", "Ingrid", "June"])),
    },
  ],
  image: [{ path: "image", before: { id: BLOSSOM, type: "image" }, after: { id: OAK, type: "image" } }],
  instant: [{ path: "starts", before: "2027-04-14T16:00:00Z", after: "2027-04-21T16:00:00Z" }],
  reference: [{ path: "speaker", before: { id: "0195f3b0-0000-7000-8000-000000000101", type: "author" }, after: { id: "0195f3b0-0000-7000-8000-0000000000a2", type: "author" } }],
  number: [{ path: "seats", before: 40, after: 60 }],
  link: [{ path: "signUp", before: null, after: { kind: "external", href: "https://events.example.org/garden-talk" } }],
};

/** The two images' entries and their files' thumbnails. */
function imageHost(call: Call): Answer {
  const file = (sha: string, name: string) => ({ sha256: sha, name, mediaType: "image/jpeg", size: 245_760, width: 1600, height: 1067 });
  const entry = (id: string, alt: string, sha: string, name: string) => ({
    status: 200,
    body: { id, type: "image", locale: null, sys: { site: null, version: 1, revision: 1, status: "published", title: alt, url: null, locales: [], parent: null, leases: [] }, fields: { alt, blob: file(sha, name) } },
  });
  if (call.path.startsWith(`/api/authoring/v1/entries/${BLOSSOM}`)) return entry(BLOSSOM, "Apple trees in bloom", "c1".repeat(32), "apple-trees.jpg");
  if (call.path.startsWith(`/api/authoring/v1/entries/${OAK}`)) return entry(OAK, "The old oak in the courtyard", "c2".repeat(32), "old-oak.jpg");
  const picture = /\/uploads\/([0-9a-f]+)\/file/.exec(call.path)?.[1];
  if (picture && pictures[picture]) return { status: 200, headers: { "content-type": "image/svg+xml" }, body: pictures[picture] };
  return undefined;
}

function Diff({ example }: { example: keyof typeof examples }) {
  const { lang } = useI18n();
  const model = readForm(manifest as JsonValue, lang);
  return (
    <div className="story-diff">
      {groupChanges(examples[example] ?? []).map((group) => (
        <FieldChanges key={group.field} group={group} type="eventPage" model={model} titles={titles} />
      ))}
    </div>
  );
}

/**
 * The rendered field diff a changeset's page shows: each field by its label in the UI language, before and after side
 * by side (stacked on a phone), rich text block by block with what was removed and added marked, references by their
 * titles, times in the reader's zone. Item keys appear only in tooltips.
 */
const meta = {
  title: "Changesets/Field diff",
  component: Diff,
  args: { example: "text" },
  argTypes: { example: { control: "select", options: Object.keys(examples) } },
} satisfies Meta<typeof Diff>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Text: Story = {};
export const Added: Story = { args: { example: "added" } };
export const RichText: Story = { args: { example: "richText" } };
export const RichTextEdits: Story = { args: { example: "richTextEdits" } };
/** Links in rich text: a changed address is deleted and inserted, a link's address follows its text. */
export const RichTextLinks: Story = { args: { example: "richTextLinks" } };

/** A table diffed by row: the header row always shown, unchanged rows folded, a changed cell word by word. */
export const Table: Story = { args: { example: "table" } };
/** An image changed: each side's thumbnail (read through uploads.file) with its title, file name and size. */
export const Image: Story = { args: { example: "image" }, parameters: { fakeHost: imageHost } };
export const Instant: Story = { args: { example: "instant" } };
export const Reference: Story = { args: { example: "reference" } };
export const NumberValue: Story = { args: { example: "number" } };
export const Link: Story = { args: { example: "link" } };

/** One value shown on its own (the history's and the conflict's views use it): a component inside rich text. */
export const AValue: Story = {
  render: () => <Value />,
};

function Value() {
  const { lang } = useI18n();
  const model = readForm(manifest as JsonValue, lang);
  const def = model.types.get("eventPage")?.fields.find((f) => f.key === "body") ?? null;
  return def ? <FieldValue value={doc("Bring your questions and a cutting or two.", quote)} def={def} model={model} titles={titles} /> : null;
}

