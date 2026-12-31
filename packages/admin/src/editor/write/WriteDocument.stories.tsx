// Covers: ListLine.tsx (a component list's last line in write mode, through the document)
import type { Meta, StoryObj } from "@storybook/react-vite";
import type { Json } from "../../../testing/fakeHost.js";
import { ScratchForm, formHost, type Scratch } from "../../../testing/editorStory.js";
import { ids } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { WriteDocument } from "./WriteDocument.js";

const fields: Json[] = [
  { key: "slug", kind: "slug", builtIn: true, required: true, nullable: false },
  { key: "heading", kind: "text", label: "Heading", placeholder: "Give it a heading", required: true, constraints: { maxLength: 120 } },
  { key: "summary", kind: "text", label: "Summary", placeholder: "Say what it's about in a sentence or two", multiLine: true, nullable: true, constraints: { maxLength: 300 } },
  { key: "hero", kind: "asset", label: "Lead image", targets: [], nullable: true },
  { key: "body", kind: "richText", label: "Text", placeholder: "Start writing, or type / for headings, lists and quotes", components: [] },
  { key: "sections", kind: "components", label: "Sections", description: "Banners and quotes after the text.", components: ["banner", "quote"], default: [] },
  { key: "publishedOn", kind: "date", label: "Published on", group: "Details", nullable: true },
  { key: "author", kind: "ref", label: "Author", targets: ["page"], group: "Details", nullable: true },
  { key: "tags", kind: "refs", label: "Tags", targets: ["page"], group: "Details", default: [] },
  { key: "seo", kind: "object", object: "SeoMeta", label: "Search engines", group: "SEO" },
];
const types: Json[] = [
  { key: "banner", kind: "component", name: "Banner", label: "Banner", description: "A heading and a line across the page.", titleField: "headline", fields: [{ key: "headline", kind: "text", label: "Headline", required: true }, { key: "text", kind: "text", label: "Text", multiLine: true, nullable: true }] },
  { key: "quote", kind: "component", name: "Quote", label: "Quote", description: "A quotation set apart from the text.", fields: [{ key: "text", kind: "text", label: "Quotation", multiLine: true }] },
];
const objects: Json[] = [{ name: "SeoMeta", fields: [{ key: "title", kind: "text", label: "Title", nullable: true, constraints: { maxLength: 60 } }, { key: "description", kind: "text", label: "Description", multiLine: true, nullable: true }] }];

const doc = (...content: Json[]): Json => ({ type: "doc", attrs: { schemaVersion: 1 }, content });
const para = (text: string): Json => ({ type: "paragraph", content: [{ type: "text", text }] });

const filled: Scratch = {
  fields,
  types,
  objects,
  values: {
    slug: "garden-talk-in-april",
    heading: "Garden talk in April",
    summary: "Bring your questions about spring planting: our gardener answers them over coffee.",
    hero: null,
    body: doc(para("The library's garden opens for the season with a talk on what to sow now, and what can wait until May."), para("Seeds to swap are welcome.")),
    sections: [{ key: "q1", type: "quote", fields: { text: "Plant what you love to eat." } }],
    publishedOn: "2027-04-02",
    author: { id: ids.about, type: "page" },
    tags: [],
    seo: { title: "Garden talk", description: null },
  },
};

const empty: Scratch = { fields, types, objects, values: { slug: "", heading: "", summary: null, hero: null, body: doc(), sections: [], publishedOn: null, author: null, tags: [], seo: {} } };

function Document({ scratch }: { scratch: Scratch }) {
  return (
    <StoryRouter path="/entries/sample">
      <div className="story-wide story-pad editor" data-layout="write">
        <ScratchForm scratch={scratch}>
          {({ type }) => (
            <form className="editor-form write-panel" aria-label="Sample" onSubmit={(e) => e.preventDefault()}>
              <WriteDocument type={type} />
            </form>
          )}
        </ScratchForm>
      </div>
    </StoryRouter>
  );
}

/**
 * Write mode's document: the entry laid out from its fields' order and groups. The first text field is the title and the
 * next the subtitle; the grouped fields are chips under them (Details, then SEO, the slug first); every other field is a
 * place in the flow: the lead image, the text, and the Sections list built in place as blocks with a last line that adds
 * by `/` (or by typing, into the list's one text-like type, Quote here). Enter in the title goes on; ArrowUp goes back.
 */
const meta = {
  title: "Editor/Write mode",
  component: Document,
  args: { scratch: filled },
  parameters: { fakeHost: formHost(filled) },
} satisfies Meta<typeof Document>;

export default meta;
type Story = StoryObj<typeof meta>;

/** An article being written: the title, the subtitle, its chips, the text and one quote. */
export const Filled: Story = {};

/** A new one: each place says what goes there (`[Display(Placeholder)]`), and the empty chips are dashed. */
export const Empty: Story = { args: { scratch: empty }, parameters: { fakeHost: formHost(empty) } };

const box: Json = {
  key: "box",
  kind: "component",
  name: "Box",
  label: "Box",
  titleField: "title",
  fields: [
    { key: "title", kind: "text", label: "Title", constraints: { maxLength: 80 } },
    { key: "text", kind: "richText", label: "Text" },
  ],
};
const nested: Scratch = {
  fields: [
    { key: "heading", kind: "text", label: "Heading", placeholder: "Give it a heading", required: true, constraints: { maxLength: 120 } },
    { key: "body", kind: "richText", label: "Text", placeholder: "Start writing", components: ["box"] },
  ],
  types: [box],
  values: {
    slug: "garden-talk-in-april",
    heading: "Garden talk in April",
    body: doc(
      para("Press / for lists, quotes and boxes."),
      {
        type: "component",
        attrs: {
          key: "b1",
          componentType: "box",
          fields: {
            title: "Before you glue a chair",
            text: doc(
              {
                type: "bulletList",
                content: [
                  { type: "listItem", content: [{ type: "paragraph", content: [{ type: "text", text: "Turn it upside down." }] }] },
                  { type: "listItem", content: [{ type: "paragraph", content: [{ type: "text", text: "Close the door." }] }] },
                  { type: "listItem", content: [{ type: "paragraph", content: [{ type: "text", text: "C" }] }] },
                ],
              },
            ),
          },
        },
      },
    ),
  },
};

/** A component in write mode's text with a rich-text field of its own. */
export const NestedRichText: Story = { args: { scratch: nested }, parameters: { fakeHost: formHost(nested) } };
