import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, userEvent, within } from "storybook/test";
import { Frame } from "../components/Shell.js";
import { assetHost, assetIds, changesets, editorHost, ids, people, sharedAuthorHost, sharedAuthorId } from "../../testing/fixtures.js";
import { leaseOf, presentAt, withOthers } from "../../testing/live.js";
import { matchedHost, matchedIds, matchedWorld } from "../../testing/matchedFixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { EntryEditorPage } from "./EntryEditor.js";
import type { EditorMode } from "./search.js";

// Covers: EditorStage.tsx

function EditorPage({ entry = ids.gardenTalk, locale = "en", changeset = null, mode, field }: { entry?: string; locale?: "en" | "nb"; changeset?: string | null; mode?: EditorMode; field?: string }) {
  const localized = entry === ids.gardenTalk || entry === matchedIds.checklist;
  const search = { ...(localized ? { locale } : {}), ...(changeset ? { changeset } : {}), ...(mode ? { mode } : {}), ...(field ? { field } : {}) };
  return (
    <StoryRouter path={`/entries/${entry}`}>
      <Frame>
        <EntryEditorPage id={entry} search={search} />
      </Frame>
    </StoryRouter>
  );
}

/**
 * An entry on the stage (docs/spec/13-admin.md#layout): its page from the window's top to the bar, whose modes are Browse
 * (where a page opens), Edit and Translate. All fields opens the drawer on the right, with the problems, the details and
 * the history as its other tabs. An entry without a page to show has its form on the stage.
 */
const meta = {
  title: "Editor/Entry editor",
  component: EditorPage,
  parameters: { layout: "fullscreen", fakeHost: editorHost(), previewSite: true },
} satisfies Meta<typeof EditorPage>;

export default meta;
type Story = StoryObj<typeof meta>;

/** A page as it opens: Browse, with nothing over it. */
export const Browse: Story = {};

/** Edit with a field opened from the page: the drawer beside the page. */
export const Edit: Story = { args: { mode: "edit", field: "summary" } };

/** On a tablet. */
export const Tablet: Story = { args: { mode: "edit" }, globals: { viewport: { value: "tablet", isRotated: false } } };

/** On a phone: the page first, the modes on a row over the bar. */
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };

/** On a phone, for someone who asks for an approval: the longer word is all there. */
export const PhoneAsking: Story = { args: { mode: "edit" }, parameters: { fakeHost: editorHost({ asks: true }) }, globals: { viewport: { value: "mobile2", isRotated: false } } };

/** The same in a request, whose name is in the switch. */
export const PhoneAskingInARequest: Story = {
  args: { mode: "edit", changeset: changesets.april },
  parameters: { fakeHost: editorHost({ asks: true, changeset: changesets.april }), workingIn: changesets.april },
  globals: { viewport: { value: "mobile2", isRotated: false } },
};

/** On a phone with the drawer open: over the page, down to the bar. */
export const PhoneAllFields: Story = { args: { mode: "edit", field: "summary" }, globals: { viewport: { value: "mobile2", isRotated: false } } };

/** Translate: Norwegian beside English, field by field, on the stage. */
export const Translation: Story = { args: { mode: "translate" } };

/** In a changeset: the bar in its colour, and the fields it changes marked in it. */
export const InAChangeset: Story = {
  args: { changeset: changesets.april, mode: "edit", field: "summary" },
  parameters: { fakeHost: editorHost({ changeset: changesets.april }), workingIn: changesets.april },
};

/** A publish changed the summary while the draft did too: the conflict marker, yours and theirs side by side. */
export const WithAConflict: Story = { args: { mode: "edit", field: "summary" }, parameters: { fakeHost: editorHost({ conflict: true }) } };

/** Claude has the form open for Kari: a neutral note with its spark and name, and Take over. */
export const AgentsLease: Story = { args: { mode: "edit" }, parameters: { fakeHost: editorHost({ agentLease: true }) } };

/** Nora writes the summary: that field is hers for now, with Take over, and the others take text. The bar has everyone who is here. */
export const OneFieldClaimed: Story = {
  args: { mode: "edit", field: "summary" },
  parameters: {
    fakeHost: withOthers(editorHost(), {
      present: [presentAt(ids.gardenTalk, people.nora, { locale: "en" }), presentAt(ids.gardenTalk, { ...people.kari, client: "Claude" }, { locale: "nb", changeset: changesets.claude })],
      leases: { [ids.gardenTalk]: [leaseOf(people.nora, "summary", { locale: "en" })] },
    }),
  },
};

/** A shared author, for someone whose grant is limited to one site: read-only, shared across sites (from sys.rights). */
export const SharedAcrossSites: Story = { args: { entry: sharedAuthorId }, parameters: { fakeHost: sharedAuthorHost() } };

/** A page of the events site, which has no preview address here: the form says so, and the preview isn't offered. */
export const SiteWithoutPreview: Story = { parameters: { fakeHost: editorHost({ site: "events" }) } };

/** Outside the reader's grant limits (M21-B): the page to browse, and the form read-only, saying why, with no Publish, Delete or lease. */
export const OutsideLimits: Story = { args: { field: "summary" }, parameters: { fakeHost: editorHost({ rights: { variant: [], invariant: [] } }) } };

/** A translator limited to Norwegian on the English page's shared fields: they are read-only, the variant's fields not. */
export const SharedFieldsLimited: Story = {
  args: { mode: "edit", field: "summary" },
  parameters: { fakeHost: editorHost({ rights: { variant: ["content.write"], invariant: [] } }) },
};

/** After Check for problems ("…" menu): the drawer on Problems, what to fix in the bar, each problem linked to its field. */
export const WithProblems: Story = {
  parameters: { fakeHost: editorHost({ problems: true }) },
  play: async ({ canvasElement }) => {
    const page = within(canvasElement);
    await userEvent.click(await page.findByTestId("editor-more"));
    await userEvent.click(await within(document.body).findByRole("menuitem", { name: /Check for problems|Se etter problemer/ }));
    await expect(await page.findByTestId("problems-panel")).toBeTruthy();
  },
};

/**
 * An image's form (an asset), which it opens on: the file large as the focal point picker with its facts and Replace, the
 * alt text, and where it is used under Details. Browse shows the page that uses it.
 */
export const AnImage: Story = { args: { entry: assetIds.blossom }, parameters: { fakeHost: assetHost() } };

/** The page that uses an image, cropped as the site crops it. */
export const AnImageOnItsPage: Story = { args: { entry: assetIds.blossom, mode: "browse" }, parameters: { fakeHost: assetHost() } };

/** A matched list in English: one list, its items, and what adding, moving and removing them does. */
export const MatchedList: Story = {
  args: { entry: matchedIds.checklist, mode: "edit" },
  parameters: { fakeHost: matchedHost(matchedWorld()) },
};

/** A matched list in Norwegian, with a new item not translated yet: English stands beside its empty field as a hint. */
export const MatchedListNeedsText: Story = {
  args: { entry: matchedIds.checklist, locale: "nb", mode: "edit" },
  parameters: { fakeHost: matchedHost(matchedWorld({ missing: ["nb"] })) },
};

/** The language menu marks the language that lacks a matched-list text, in words a screen reader hears too. */
export const MatchedListLanguageMenu: Story = {
  args: { entry: matchedIds.checklist, mode: "edit" },
  parameters: { fakeHost: matchedHost(matchedWorld({ missing: ["nb"] })) },
  play: async () => {
    await userEvent.click(await within(document.body).findByTestId("locale-switcher"));
    await expect(await within(document.body).findByTestId("locale-missing-nb")).toBeTruthy();
  },
};

/** A grant limited to this language: the texts stay editable, the item controls are off and say why. */
export const MatchedListLimited: Story = {
  args: { entry: matchedIds.checklist, mode: "edit" },
  parameters: { fakeHost: matchedHost(matchedWorld({ rights: { variant: ["content.write", "content.publish"], invariant: [] } })) },
};
