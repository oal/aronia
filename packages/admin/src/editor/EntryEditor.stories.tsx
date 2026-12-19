import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { expect, userEvent, within } from "storybook/test";
import { Frame } from "../components/Shell.js";
import { assetHost, assetIds, changesets, editorHost, ids, sharedAuthorHost, sharedAuthorId } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { EntryEditorPage } from "./EntryEditor.js";

const TRANSLATION_KEY = "aronia:translation";

function EditorPage({ entry = ids.gardenTalk, locale = "en", changeset = null, translating = false }: { entry?: string; locale?: "en" | "nb"; changeset?: string | null; translating?: boolean }) {
  // Translation mode is the tab's (sessionStorage), read when the form opens.
  useState(() => {
    try {
      if (translating) sessionStorage.setItem(TRANSLATION_KEY, locale === "en" ? "nb" : "en");
      else sessionStorage.removeItem(TRANSLATION_KEY);
    } catch {
      // Without storage the form opens without translation mode.
    }
    return null;
  });
  const search = { ...(entry === ids.gardenTalk ? { locale } : {}), ...(changeset ? { changeset } : {}) };
  return (
    <StoryRouter path={`/entries/${entry}`}>
      <Frame>
        <EntryEditorPage id={entry} search={search} />
      </Frame>
    </StoryRouter>
  );
}

/**
 * The entry editor (docs/spec/13-admin.md#layout). From 1180 px wide, the Canvas layout: the rail folded to icons, a
 * two-row header across the width, the preview at a real device width (scaled to fit) as the main area, and the form as
 * an inspector on the right with Fields, Problems and Details tabs. Narrower, and in translation mode at any width, the
 * form is a centred column and the header's Preview opens the preview as a sheet.
 */
const meta = {
  title: "Editor/Entry editor",
  component: EditorPage,
  parameters: { layout: "fullscreen", fakeHost: editorHost(), previewSite: true },
} satisfies Meta<typeof EditorPage>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Canvas: the preview beside the inspector (at 1180 px and wider). */
export const Canvas: Story = {};

/** Narrow (a tablet): the form in a centred column, the preview behind the header's Preview button, as a sheet. */
export const Narrow: Story = { globals: { viewport: { value: "tablet", isRotated: false } } };

/** On a phone: the sheet takes the whole screen. */
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };

/** Translation mode: Norwegian beside English, field by field, in the column at any width. */
export const Translation: Story = { args: { translating: true } };

/** In a changeset: its token in the header, the fields it changes marked in its colour. */
export const InAChangeset: Story = {
  args: { changeset: changesets.april },
  parameters: { fakeHost: editorHost({ changeset: changesets.april }), workingIn: changesets.april },
};

/** A publish changed the summary while the draft did too: the conflict marker, yours and theirs side by side. */
export const WithAConflict: Story = { parameters: { fakeHost: editorHost({ conflict: true }) } };

/** Claude has the form open for Kari: a neutral note with its spark and name, and Take over. */
export const AgentsLease: Story = { parameters: { fakeHost: editorHost({ agentLease: true }) } };

/** Outside the reader's grant limits (M21-B): the form read-only, saying why, with no Publish, Delete or lease. */
/** A shared author, for someone whose grant is limited to one site: read-only, shared across sites (from sys.rights). */
export const SharedAcrossSites: Story = { args: { entry: sharedAuthorId }, parameters: { fakeHost: sharedAuthorHost() } };

/** A page of the events site, which has no preview address here: the form says so, and the preview isn't offered. */
export const SiteWithoutPreview: Story = { parameters: { fakeHost: editorHost({ site: "events" }) } };

export const OutsideLimits: Story = { parameters: { fakeHost: editorHost({ rights: { variant: [], invariant: [] } }) } };

/** A translator limited to Norwegian on the English page's shared fields: they are read-only, the variant's fields not. */
export const SharedFieldsLimited: Story = {
  parameters: { fakeHost: editorHost({ rights: { variant: ["content.write"], invariant: [] } }) },
};

/** After Check for problems ("…" menu): the Problems tab, the count in the header, each problem linked to its field. */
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
 * An image's form (an asset): the file large as the focal point picker with its facts and Replace, the alt text, and
 * where it is used under Details. Its preview is a page that uses it, cropped as the site crops it.
 */
export const AnImage: Story = { args: { entry: assetIds.blossom }, parameters: { fakeHost: assetHost() } };

/** An image's form on a tablet: the form in the column, the page that uses it behind Preview. */
export const AnImageNarrow: Story = { args: { entry: assetIds.blossom }, parameters: { fakeHost: assetHost() }, globals: { viewport: { value: "tablet", isRotated: false } } };
