import type { Meta, StoryObj } from "@storybook/react-vite";
import { assetHost, changesets } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { AssetLibraryPage } from "./AssetLibrary.js";
import type { AssetSearch } from "./search.js";

function Library({ search }: { search: AssetSearch }) {
  return (
    <StoryRouter path="/assets">
      <AssetLibraryPage search={search} />
    </StoryRouter>
  );
}

/**
 * The media library: the model's assets in the tab's layer, newest edit first, as a grid of thumbnails (cropped at
 * their focal points, drafts' files too) or a list; filtered by asset type, media, status, edited by me and deleted,
 * and searched by title, all in the address. Files dropped anywhere on it, or chosen with Upload files, become assets
 * where the tab's edits go.
 */
const meta = {
  title: "Assets/Library",
  component: Library,
  args: { search: {} },
  parameters: { fakeHost: assetHost() },
} satisfies Meta<typeof Library>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The grid: an unpublished image by Claude (named by its file), a changed one, a PDF. */
export const Grid: Story = {};

/** The same as a list with its columns. */
export const List: Story = { args: { search: { view: "list" } } };

/** Searched and filtered: images only. */
export const Filtered: Story = { args: { search: { media: "image", q: "reading" } } };

/** The deleted assets, with Restore. */
export const Deleted: Story = { args: { search: { deleted: true } } };

/** In a changeset: uploads go there; shared-draft-only assets are marked. */
export const InAChangeset: Story = { parameters: { workingIn: changesets.april } };

/** Nothing uploaded yet. */
export const Empty: Story = { parameters: { fakeHost: assetHost({ empty: true }) } };

/** On a phone: two columns, the filters folded. */
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };
