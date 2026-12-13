// Covers: parts.tsx (each row's locale tokens and the avatars of who has it open)
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useSite } from "../../app.js";
import { changesets, ids, libraryHost } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { useContentModel, useSiteLocale } from "./ContentLayout.js";
import { ContentTree } from "./ContentTree.js";

function Tree({ deleted, open }: { deleted: boolean; open: boolean }) {
  return (
    <StoryRouter path="/content">
      <TreeOf deleted={deleted} open={open} />
    </StoryRouter>
  );
}

function TreeOf({ deleted, open }: { deleted: boolean; open: boolean }) {
  const { model } = useContentModel();
  const { site } = useSite();
  const locale = useSiteLocale();
  if (!model || site === null) return null;
  return <ContentTree model={model} site={site} locale={locale} search={deleted ? { deleted: true } : {}} initialExpanded={open ? [ids.home, ids.news] : []} />;
}

/**
 * The site's page tree: rows with the page's type, each locale's status as a token, whether it is on the site, who has
 * it open, and its menu (New child page, Move to…, Cut, Duplicate, Unpublish, Delete). Arrows, Home/End and
 * type-ahead move through it; Alt+Up/Down, Ctrl+X/V and drag-and-drop move pages.
 */
const meta = {
  title: "Content/Page tree",
  component: Tree,
  args: { deleted: false, open: true },
  parameters: { layout: "padded", fakeHost: libraryHost() },
} satisfies Meta<typeof Tree>;

export default meta;
type Story = StoryObj<typeof meta>;

/** In the shared draft: Nora has Opening hours open; Claude About us; Board members isn't on the site yet. */
export const SharedDraft: Story = {};

/** In a changeset: its changes in the changeset's colour; a page moved there, and a new one. */
export const InAChangeset: Story = { parameters: { workingIn: changesets.april } };

/** Folded: the top level only. */
export const Folded: Story = { args: { open: false } };

/** The deleted pages, with Restore and the pages hidden under one. */
export const DeletedPages: Story = { args: { deleted: true } };

/**
 * Ola as an author limited to News (M21-B, grant limits): the notice says why, News and its stories are his to change,
 * and every other page is read-only (a chip, no drag handle, a menu that only opens or duplicates it).
 */
export const LimitedToASubtree: Story = { parameters: { fakeHost: libraryHost({ limitedTo: ids.news }) } };
