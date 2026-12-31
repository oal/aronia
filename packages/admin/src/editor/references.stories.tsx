// Covers: AssetPicker.tsx, references.tsx (the reference editors builtins.ts registers, through the scratch form)
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { problem, type Json } from "../../testing/fakeHost.js";
import { FieldStates, SAMPLE_ID, ScratchForm, formHost, statesHost, type FieldStatesProps, type Scratch } from "../../testing/editorStory.js";
import { ids } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { CreatedForm } from "./CreatedForm.js";
import { CreateStep } from "./CreateEntry.js";
import { AssetPicker } from "./AssetPicker.js";
import { EntryPicker } from "./Picker.js";
import { PictureText } from "./PictureText.js";
import type { Entry } from "./session.js";

function Field(props: FieldStatesProps) {
  return (
    <StoryRouter path="/entries/sample">
      <FieldStates {...props} />
    </StoryRouter>
  );
}

const ingrid: Json = { id: "0195f3b0-0000-7000-8000-0000000000a2", type: "author", sys: { title: "Ingrid Berg" } };
const per: Json = { id: "0195f3b0-0000-7000-8000-000000000101", type: "author", sys: { title: "Per Hansen" } };
const blossom: Json = { id: "0195f3b0-0000-7000-8000-0000000003a1", type: "image", sys: { title: "Apple trees in bloom" } };

/** The types the fields point at. */
const picture: { [key: string]: Json } = { key: "image", kind: "asset", targets: ["image"], label: "Image", nullable: true };
const targets: Json[] = [
  { key: "author", kind: "entry", name: "Author", label: "Author", titleField: "name", fields: [{ key: "name", kind: "text", label: "Name", required: true }] },
  { key: "article", kind: "entry", name: "Article", label: "Article", localized: true, titleField: "title", fields: [{ key: "title", kind: "text", label: "Title", required: true, localized: true }] },
  { key: "landingPage", kind: "page", name: "Landing page", label: "Landing page", localized: true, titleField: "title", route: { pattern: "{parent}/{slug}", tree: true }, fields: [{ key: "title", kind: "text", label: "Title", required: true, localized: true }] },
  { key: "image", kind: "asset", name: "Image", label: "Image", assetKind: "image", titleField: "alt", fields: [{ key: "alt", kind: "text", label: "Alt text" }, { key: "decorative", kind: "boolean", label: "Decorative" }, { key: "file", kind: "blob" }] },
];

/**
 * The editors that point elsewhere (registered in builtins.ts), each in its four states: a reference and a reference
 * list (through the entry picker), a link (internal through the picker, or an address), an asset (the picker over the
 * asset types, or an upload in place) and an asset type's own file.
 */
const meta = {
  title: "Editor/Fields/References",
  component: Field,
  parameters: { layout: "padded" },
} satisfies Meta<typeof Field>;

export default meta;
type Story = StoryObj<typeof meta>;

function story(props: FieldStatesProps): Story {
  return { args: props, parameters: { fakeHost: statesHost(props) } };
}

export const Reference = story({ label: "Speaker", field: { kind: "ref", targets: ["author"], nullable: true }, value: ingrid, problem: "Speaker must be published before the event.", types: targets });

export const ReferenceList = story({ label: "Hosts", field: { kind: "refs", targets: ["author"], default: [], constraints: { maxItems: 3 } }, value: [ingrid, per], problem: "Hosts holds at most 3 entries.", types: targets });

export const Link = story({ label: "Sign-up link", field: { kind: "link", nullable: true }, value: { kind: "external", href: "https://events.example.org/garden-talk" }, problem: "Sign-up link must be an https address." });

export const InternalLink = story({ label: "Read more", field: { kind: "link", nullable: true }, value: { kind: "internal", ref: { id: ids.hours, type: "landingPage", sys: { title: "Opening hours" } }, anchor: "spring" }, problem: "Read more points at a page that isn't published.", types: targets });

export const Asset = story({ label: "Image", field: { kind: "asset", targets: ["image"], nullable: true }, value: blossom, problem: "Image needs alt text.", types: targets });

/** The host of a field whose chosen entry was deleted: it isn't found, and its events say why. */
function goneHost(props: FieldStatesProps, deleted = true) {
  return statesHost(props, (call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    const at = `/api/authoring/v1/entries/${(props.value as { id: string }).id}`;
    if (path === at) return problem(404, "not_found", "entry", "There is no entry.", "Check the id.");
    if (path !== `${at}/events`) return undefined;
    return deleted
      ? { status: 200, body: { items: [{ id: "0195f3b0-0000-7000-8000-00000000e001", type: "entry.deleted", changeset: null, actor: { kind: "user", id: "ola@example.com", client: null, name: "Ola Nordmann" }, at: "2026-11-29T09:00:00Z", payload: {} }], next: null } }
      : problem(404, "not_found", "entry", "There is no entry.", "Check the id.");
  });
}

const untitled = (value: Json): Json => ({ ...(value as { [key: string]: Json }), sys: { title: null } });
const gonePicture: FieldStatesProps = { ...Asset.args!, value: untitled(blossom) } as FieldStatesProps;
const goneSpeaker: FieldStatesProps = { ...Reference.args!, value: untitled(ingrid) } as FieldStatesProps;

/** The chosen picture was deleted: the field says so, and choosing another is the way on. */
export const DeletedPicture: Story = { args: gonePicture, parameters: { fakeHost: goneHost(gonePicture) } };
export const DeletedReference: Story = { args: goneSpeaker, parameters: { fakeHost: goneHost(goneSpeaker) } };
/** The core doesn't say it is there: deleted long ago, or not the person's to read. */
export const PictureOutOfSight: Story = { args: gonePicture, parameters: { fakeHost: goneHost(gonePicture, false) } };

/** A picture whose use has a text of its own: that one comes first, and a line says so. */
export const PictureWithItsOwnText: Story = {
  render: () => (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={{ fields: [], values: {}, types: [{ key: "scene", kind: "page", name: "Scene", label: "Scene", localized: true, fields: [picture, { key: "imageAlt", kind: "text", label: "Text for the picture here", nullable: true }] }, ...targets] }}>
        {({ model }) => (
          <PictureText
            picture={{ id: ids.home, type: "image", locale: null, fields: { alt: "Apple trees in bloom" }, sys: { title: "Apple trees in bloom", locales: [], site: null } } as unknown as Entry}
            path="image"
            owner={{ type: "scene" }}
            field={model.types.get("scene")!.fields[0]!}
            readOnly={false}
          />
        )}
      </ScratchForm>
    </StoryRouter>
  ),
  args: { label: "Image", field: { kind: "asset", targets: ["image"] }, value: blossom, problem: "", types: targets },
};

export const File = story({
  label: "File",
  field: { kind: "blob", nullable: true },
  value: { sha256: "9f2c1e7a4b3d5f60718293a4b5c6d7e8f9a0b1c2d3e4f5a6b7c8d9e0f1a2b3c4", name: "apple-trees.jpg", mediaType: "image/jpeg", width: 1600, height: 1067, size: 234_000 },
  problem: "File is larger than 20 MB.",
});

const scratch: Scratch = { fields: [{ key: "speaker", kind: "ref", targets: ["author", "article"], label: "Speaker", nullable: true }], values: {}, types: targets };

const formTarget: Json = {
  key: "form",
  kind: "entry",
  name: "Form",
  label: "Form",
  localized: true,
  titleField: "title",
  allowedSites: ["main"],
  fields: [
    { key: "title", kind: "text", label: "Title", required: true, localized: true },
    { key: "submitText", kind: "text", label: "Send button text", required: true, localized: true },
    { key: "successMessage", kind: "text", label: "Message after sending", nullable: true, localized: true },
  ],
};
const formScratch: Scratch = { fields: [], values: {}, types: [formTarget, ...targets] };

function PickerOpen({ assets }: { assets?: boolean }) {
  const [open, setOpen] = useState(true);
  const shared = { isOpen: open, onOpenChange: setOpen, changeset: null, onPick: () => setOpen(false) };
  return (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={scratch}>
        {({ model }) =>
          assets ? (
            <AssetPicker {...shared} model={model} types={["image"]} title="Choose a picture for Image" place={{ from: "reference", site: "main", locale: "en", required: false }} />
          ) : (
            <EntryPicker {...shared} model={model} targets={["author", "article"]} title="Choose a speaker" />
          )
        }
      </ScratchForm>
    </StoryRouter>
  );
}

/** The entry picker: search, the type filter, each result's title, type, status and locales; Create new at its foot. */
export const EntryPickerDialog: Story = {
  args: Reference.args!,
  render: () => <PickerOpen />,
  parameters: { fakeHost: formHost(scratch) },
};

/** The asset picker: the media library, with Use picture in the bar, and Upload, which makes the asset where the form writes. */
export const AssetPickerDialog: Story = {
  args: Asset.args!,
  render: () => <PickerOpen assets />,
  parameters: { fakeHost: formHost(scratch) },
};

/** The same on a phone: the pictures first, the filters a press away. */
export const AssetPickerPhone: Story = { ...AssetPickerDialog, globals: { viewport: { value: "mobile1", isRotated: false } } };

/** Create new, from the picker: the type, title, slug and parent. */
export const CreateNew: Story = {
  args: Reference.args!,
  render: () => (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={scratch}>
        {({ model }) => (
          <div className="dialog picker story-dialog" role="dialog" aria-label="Create new">
            <CreateStep types={[model.types.get("author")!, model.types.get("article")!].filter(Boolean)} onCreated={() => undefined} onBack={() => undefined} />
          </div>
        )}
      </ScratchForm>
    </StoryRouter>
  ),
  parameters: { fakeHost: formHost(scratch) },
};

const siteLimitedScratch: Scratch = {
  fields: [],
  values: {},
  types: [
    {
      key: "quote",
      kind: "entry",
      name: "Quote",
      label: "Quote",
      titleField: "text",
      allowedSites: ["main", "events"],
      fields: [{ key: "text", kind: "text", label: "Text", required: true }],
    },
  ],
  sys: { site: null },
};

/** Create new for a type allowed in several sites with no current site (under All sites, or from a shared entry): the step asks for the site. */
export const CreateNewWithSite: Story = {
  args: Reference.args!,
  render: () => (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={siteLimitedScratch}>
        {({ model }) => (
          <div className="dialog picker story-dialog" role="dialog" aria-label="Create new">
            <CreateStep types={[model.types.get("quote")!]} onCreated={() => undefined} onBack={() => undefined} />
          </div>
        )}
      </ScratchForm>
    </StoryRouter>
  ),
  parameters: {
    fakeHost: formHost(siteLimitedScratch, (call) =>
      new URL(call.path, "https://cms.example.com").pathname === "/api/authoring/v1/sites"
        ? {
            status: 200,
            body: {
              items: [
                { id: "main", locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Main", labels: { en: "Main", nb: "Hoved" } },
                { id: "events", locales: ["en"], defaultLocale: "en", urlStrategy: "localePrefixExceptDefault", origin: null, aliases: [], indexable: false, label: "Events", labels: { en: "Events", nb: "Arrangementer" } },
              ],
            },
          }
        : undefined),
  },
};

/** Create new's second step: the new entry's form, and Done, which picks it. */
export const CreateNewForm: Story = {
  args: Reference.args!,
  render: () => (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={scratch}>
        {({ session, type }) => (
          <div className="dialog picker story-dialog" role="dialog" aria-label="Create new">
            <CreatedForm changeset={null} entry={{ id: SAMPLE_ID, type: type.key, locale: null, sys: session.sys, fields: session.values } as Entry} type={type} onDone={() => undefined} />
          </div>
        )}
      </ScratchForm>
    </StoryRouter>
  ),
  parameters: { fakeHost: formHost(scratch) },
};

/** Create new from a [RequiresTargetLanguage] reference: the dialog names every language the new entry gets. */
export const CreateNewWithTargetLanguages: Story = {
  args: Reference.args!,
  render: () => (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={formScratch}>
        {({ model }) => (
          <div className="dialog picker story-dialog" role="dialog" aria-label="Create new">
            <CreateStep types={[model.types.get("form")!]} reference={{ site: "main", required: false }} languages={["en", "nb"]} onCreated={() => undefined} onBack={() => undefined} />
          </div>
        )}
      </ScratchForm>
    </StoryRouter>
  ),
  parameters: { fakeHost: formHost(formScratch) },
};

/** Create new on its own: the site's languages, with its default chosen from the start. */
export const CreateNewWithLanguages: Story = {
  args: Reference.args!,
  render: () => (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={formScratch}>
        {({ model }) => (
          <div className="dialog picker story-dialog" role="dialog" aria-label="Create new">
            <CreateStep types={[model.types.get("form")!]} scope={{ model, site: "main", changeset: null, locale: "en" }} onCreated={() => undefined} onBack={() => undefined} />
          </div>
        )}
      </ScratchForm>
    </StoryRouter>
  ),
  parameters: { fakeHost: formHost(formScratch) },
};

/** The created entry's form says which languages couldn't be added; it still opens and is picked. */
export const CreateNewFormMissingLanguages: Story = {
  args: Reference.args!,
  render: () => (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={scratch}>
        {({ session, type }) => (
          <div className="dialog picker story-dialog" role="dialog" aria-label="Create new">
            <CreatedForm changeset={null} missingLanguages={["nb"]} entry={{ id: SAMPLE_ID, type: type.key, locale: null, sys: session.sys, fields: session.values } as Entry} type={type} onDone={() => undefined} />
          </div>
        )}
      </ScratchForm>
    </StoryRouter>
  ),
  parameters: { fakeHost: formHost(scratch) },
};
