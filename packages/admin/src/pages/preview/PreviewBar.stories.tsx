import type { Meta, StoryObj } from "@storybook/react-vite";
import { changesets } from "../../../testing/fixtures.js";
import { PreviewBar } from "./PreviewBar.js";

const noop = () => undefined;

/**
 * The full-screen preview's bar (M22-A): the layer, the locale, the page's title and path, the device widths, Reload,
 * Edit, Open in a new tab and Exit, always last. It folds to a handle in the corner. Here at the bottom of the canvas,
 * as it sits along the window's bottom edge.
 */
const meta = {
  title: "Preview/Full-screen bar",
  component: PreviewBar,
  args: {
    changeset: null,
    language: "English",
    title: "Garden talk in April",
    path: "/garden-talk-in-april",
    device: "desktop",
    onDevice: noop,
    onReload: noop,
    onEdit: noop,
    other: null,
    editing: null,
    saving: null,
    onOpenTab: noop,
    onExit: noop,
    folded: false,
    onFold: noop,
  },
  parameters: { layout: "fullscreen" },
} satisfies Meta<typeof PreviewBar>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The shared drafts, at Desktop width. */
export const SharedDrafts: Story = {};

/** A changeset, its name in the changeset colour, with the heading being edited on the page. */
export const EditingInAChangeset: Story = {
  args: { changeset: changesets.april, changesetTitle: "April programme", editing: "Title", device: "tablet" },
  parameters: { workingIn: changesets.april },
};

/** After an edit on the page, saved; a region of another entry was clicked, so its editor is offered. */
export const AnotherEntryOffered: Story = { args: { saving: "Saved", other: { title: "Ingrid Berg", onPress: noop } } };

/** On a phone: no device widths (the phone is the device). */
export const Phone: Story = { args: { device: null }, parameters: { viewport: { defaultViewport: "mobile1" } } };

/** Folded to the handle in the corner. */
export const Folded: Story = { args: { folded: true } };
