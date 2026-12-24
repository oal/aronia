import type { Meta, StoryObj } from "@storybook/react-vite";
import type { JsonValue } from "@aronia-cms/client";
import type { Answer, Call } from "../../testing/fakeHost.js";
import { manifest, pictures } from "../../testing/fixtures.js";
import { useI18n } from "../i18n/i18n.js";
import { groupChanges, type Change } from "../model/diff.js";
import { readForm } from "../model/form.js";
import { FieldChanges, FieldValue, type EntryTitle, type Titles } from "./FieldDiff.js";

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

/** A paragraph with a link to an entry. */
const toEntry = (before: string, text: string, id: string, after: string, attrs: { anchor?: string } = {}): JsonValue => ({
  type: "paragraph",
  content: [{ type: "text", text: before }, { type: "text", text, marks: [{ type: "link", attrs: { kind: "internal", ref: { id, type: "landingPage" }, ...attrs } }] }, { type: "text", text: after }],
});

const quote: JsonValue = { type: "component", attrs: { key: "q1", componentType: "quote", fields: { text: "Plant in April, and the courtyard is green by June.", by: "Ingrid Berg" } } };

const cell = (text: string, header = false): JsonValue => ({ type: header ? "tableHeader" : "tableCell", content: [{ type: "paragraph", content: [{ type: "text", text }] }] });
const table = (...rows: string[][]): JsonValue => ({ type: "table", content: rows.map((row, i) => ({ type: "tableRow", content: row.map((text) => cell(text, i === 0)) })) });

const BLOSSOM = "0195f3b0-0000-7000-8000-00000000d001";
const OAK = "0195f3b0-0000-7000-8000-00000000d002";

/** Two pages with one title, one nobody titled, one the reviewer can't read, one that couldn't be loaded, one whose title sets a direction. */
const HOURS = "0195f3b0-0000-7000-8000-000000000201";
const BRANCH_HOURS = "0195f3b0-0000-7000-8000-000000000202";
const UNTITLED = "0195f3b0-0000-7000-8000-000000000203";
const UNREADABLE = "0195f3b0-0000-7000-8000-000000000204";
const UNLOADED = "0195f3b0-0000-7000-8000-000000000205";
const DIRECTED = "0195f3b0-0000-7000-8000-000000000206";

const titles: Titles = new Map<string, EntryTitle | null>([
  [BLOSSOM, { title: "Apple trees in bloom", type: "image" }],
  [OAK, { title: "The old oak in the courtyard", type: "image" }],
  ["0195f3b0-0000-7000-8000-0000000000a2", { title: "Ingrid Berg", type: "author" }],
  ["0195f3b0-0000-7000-8000-0000000000a4", { title: "Ingrid Berg", type: "author" }],
  ["0195f3b0-0000-7000-8000-000000000101", { title: "Per Hansen", type: "author" }],
  [HOURS, { title: "Opening hours", type: "landingPage", url: "/opening-hours" }],
  [BRANCH_HOURS, { title: "Opening hours", type: "landingPage", url: "/branches/harbour/opening-hours" }],
  [UNTITLED, { title: null, type: "landingPage", url: null }],
  [UNREADABLE, null],
  [UNLOADED, { title: null, type: null, url: null, failed: true }],
  [DIRECTED, { title: "Garden \u202eklat", type: "landingPage", url: "/garden-talk" }],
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
  // Marks changed on kept words: formatting names which mark, and a link says where it went before and after.
  richTextMarks: [
    {
      path: "body",
      before: doc(
        paragraph("Bring the programme to read at home."),
        paragraph("Bring ", "the ", ["old programme", "https://events.example.org/old"], " to read."),
        { type: "paragraph", content: [{ type: "text", text: "A " }, { type: "text", text: "bold", marks: [{ type: "bold" }] }, { type: "text", text: " reminder, and " }, { type: "text", text: "an italic note", marks: [{ type: "italic" }] }, { type: "text", text: "." }] },
      ),
      after: doc(
        paragraph("Bring ", ["the programme", "https://events.example.org/programme"], " to read at home."),
        paragraph("Bring ", "the ", "old programme", " to read."),
        { type: "paragraph", content: [{ type: "text", text: "A " }, { type: "text", text: "bold", marks: [{ type: "italic" }] }, { type: "text", text: " reminder, and " }, { type: "text", text: "an italic note", marks: [{ type: "italic" }] }, { type: "text", text: "." }] },
      ),
    },
  ],
  // Two links in one paragraph, the second changed: its note follows its words, telling which one moved.
  richTextTwoLinks: [
    {
      path: "body",
      before: doc(paragraph("Read ", ["the guide", "https://example.org/guide"], " and ", ["the programme", "https://events.example.org/old"], " before you come.")),
      after: doc(paragraph("Read ", ["the guide", "https://example.org/guide"], " and ", ["the programme", "https://events.example.org/new"], " before you come.")),
    },
  ],
  // Links changed, added and removed, with the words around them as they were: each says where it goes before and after.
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
  // Links to entries: another page with the same title, one without a title, one that can't be read, and an image.
  richTextEntryLinks: [
    {
      path: "body",
      before: doc(
        toEntry("See our ", "Opening hours", HOURS, " before you come."),
        toEntry("The courtyard has ", "a page of its own", HOURS, ", with a map and directions."),
        toEntry("Staff can read ", "the rota", HOURS, " for the evening."),
        toEntry("This is ", "how it looked", BLOSSOM, " last spring, in May."),
      ),
      after: doc(
        toEntry("See our ", "Opening hours", BRANCH_HOURS, " before you come.", { anchor: "easter" }),
        toEntry("The courtyard has ", "a page of its own", UNTITLED, ", with a map and directions."),
        toEntry("Staff can read ", "the rota", UNREADABLE, " for the evening."),
        toEntry("This is ", "how it looked", OAK, " last spring, in May."),
      ),
    },
  ],
  // A link's text edited: the text before and after are read each on their own.
  richTextLinkText: [
    {
      path: "body",
      before: doc(paragraph("Sign up on ", ["https://events.example.org/", "https://events.example.org/garden-talk"], " before Friday.")),
      after: doc(paragraph("Sign up on ", ["garden-talk", "https://events.example.org/garden-talk"], " before Friday.")),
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
  referenceSameTitle: [{ path: "speaker", before: { id: "0195f3b0-0000-7000-8000-0000000000a2", type: "author" }, after: { id: "0195f3b0-0000-7000-8000-0000000000a4", type: "author" } }],
  referenceListSameTitle: [
    {
      path: "speakers",
      before: [{ id: "0195f3b0-0000-7000-8000-000000000101", type: "author" }, { id: "0195f3b0-0000-7000-8000-0000000000a2", type: "author" }],
      after: [{ id: "0195f3b0-0000-7000-8000-000000000101", type: "author" }, { id: "0195f3b0-0000-7000-8000-0000000000a4", type: "author" }],
    },
  ],
  sharedSameTitle: [
    {
      path: "sections",
      before: [{ key: "s1", type: "hero", sys: { ref: HOURS }, fields: { headline: "Opening hours" } }],
      after: [{ key: "s1", type: "hero", sys: { ref: BRANCH_HOURS }, fields: { headline: "Opening hours" } }],
    },
  ],
  number: [{ path: "seats", before: 40, after: 60 }],
  link: [{ path: "signUp", before: null, after: { kind: "external", href: "https://events.example.org/garden-talk" } }],
  linkSameTitle: [{ path: "signUp", before: { kind: "internal", ref: { id: HOURS, type: "landingPage" }, anchor: null, query: null }, after: { kind: "internal", ref: { id: BRANCH_HOURS, type: "landingPage" }, anchor: "easter", query: null } }],
  linkUntitled: [{ path: "signUp", before: { kind: "internal", ref: { id: UNTITLED, type: "landingPage" }, anchor: null, query: null }, after: { kind: "internal", ref: { id: UNREADABLE, type: "landingPage" }, anchor: null, query: null } }],
  richTextUnloaded: [
    {
      path: "body",
      before: doc(toEntry("See ", "the programme", UNLOADED, " before you come to the talk.")),
      after: doc(toEntry("See ", "the programme", DIRECTED, " before you come to the talk.")),
    },
  ],
  linkUnloaded: [{ path: "signUp", before: { kind: "internal", ref: { id: UNLOADED, type: "landingPage" }, anchor: null, query: null }, after: { kind: "internal", ref: { id: DIRECTED, type: "landingPage" }, anchor: null, query: null } }],
  linkLong: [
    {
      path: "signUp",
      before: { kind: "external", href: "https://events.example.org/garden-talk" },
      after: { kind: "external", href: "https://events.example.org/2027/spring/courtyard/garden-talk-with-the-gardener?utm_source=newsletter&utm_medium=email&utm_campaign=spring-programme-2027&utm_content=the-second-link-in-the-text#tickets" },
    },
  ],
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
/** Marks changed on kept words: which formatting changed, and a link's old and new address or new-tab state. */
export const RichTextMarks: Story = { args: { example: "richTextMarks" } };
/** Two links in one paragraph: the changed link's note follows its words, so it is clear which one moved. */
export const RichTextTwoLinks: Story = { args: { example: "richTextTwoLinks" } };
/** Links in rich text: a changed, added or removed link keeps its words and says where it goes before and after. */
export const RichTextLinks: Story = { args: { example: "richTextLinks" } };

/** Links to entries: each by its entry's title and address, or its id where it has none, so two with one title are told apart. */
export const RichTextEntryLinks: Story = { args: { example: "richTextEntryLinks" } };
export const RichTextLinkText: Story = { args: { example: "richTextLinkText" } };

/** A table diffed by row: the header row always shown, unchanged rows folded, a changed cell word by word. */
export const Table: Story = { args: { example: "table" } };
/** An image changed: each side's thumbnail (read through uploads.file) with its title, file name and size. */
export const Image: Story = { args: { example: "image" }, parameters: { fakeHost: imageHost } };
export const Instant: Story = { args: { example: "instant" } };
export const Reference: Story = { args: { example: "reference" } };
/** Two references with one title are told apart by their address or id; different titles add nothing. */
export const ReferenceSameTitle: Story = { args: { example: "referenceSameTitle" } };
export const ReferenceListSameTitle: Story = { args: { example: "referenceListSameTitle" } };
/** Shared components named by the same title say which entry each comes from. */
export const SharedSameTitle: Story = { args: { example: "sharedSameTitle" } };
export const NumberValue: Story = { args: { example: "number" } };
export const Link: Story = { args: { example: "link" } };
/** A link field changed to another page with the same title: its address says which. */
export const LinkSameTitle: Story = { args: { example: "linkSameTitle" } };
export const LinkUntitled: Story = { args: { example: "linkUntitled" } };
/** An entry that couldn't be loaded, and one whose title sets a direction: the address after it reads as it is. */
export const LinkUnloaded: Story = { args: { example: "linkUnloaded" } };
export const RichTextUnloaded: Story = { args: { example: "richTextUnloaded" } };
export const LinkLong: Story = { args: { example: "linkLong" } };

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

