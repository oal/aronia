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

/** A save that didn't arrive (the connection): it is tried again by itself, or with Try again. */
export const NotSaved: Story = { args: { saving: "Not saved", state: "unsaved", onRetry: noop } };

/** An edit the CMS refused, or someone else changed too: its field in the entry editor, where it is resolved. */
export const NeedsAttention: Story = { args: { saving: "Needs your attention", state: "attention", resolve: { label: "Title", onPress: noop } } };

/** Pages left with an edit that isn't saved: back to each, or discard it. */
export const KeptEdits: Story = {
  args: {
    title: "About the library",
    path: "/about",
    kept: [
      { key: "a", title: "Garden talk in April", onBack: noop, onDiscard: noop },
      { key: "b", title: "Opening hours over Easter and the weeks after it", onBack: noop, onDiscard: noop },
    ],
  },
};

/** Someone else is editing the page: it takes no edits until they are done. */
export const SomeoneElseEditing: Story = { args: { heldBy: "Nora Hagen" } };

/** Folded while something waits for the person: the handle is marked, and named for it. */
export const FoldedWaiting: Story = { args: { folded: true, saving: "Needs your attention", state: "attention", resolve: { label: "Title", onPress: noop } } };

/** On a phone: no device widths (the phone is the device). */
export const Phone: Story = { args: { device: null }, parameters: { viewport: { defaultViewport: "mobile1" } } };

/** Folded to the handle in the corner. */
export const Folded: Story = { args: { folded: true } };
