// Covers: CompareBar.tsx, CompareToolbar.tsx, CompareFrame.tsx (the page's parts, in its states here)
import type { Meta, StoryObj } from "@storybook/react-vite";
import { changesets, compareHost, ids, publishedCompareHost } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { ComparePage } from "./ComparePage.js";
import type { CompareSearch } from "./search.js";

function Page({ id, search }: { id: string; search: CompareSearch }) {
  return (
    <StoryRouter path={`/changesets/${id}/compare`}>
      <ComparePage id={id} search={search} />
    </StoryRouter>
  );
}

/**
 * Comparing a changeset on its pages (M24): the bar with Approve… and Reject…, the rail of entries with Reviewed ticks and
 * the selected entry's pages, the two frames (Live now, With this changeset; flip below about 1100 px) and the drawer of
 * field changes. The frames here are a static sample page.
 */
const meta = {
  title: "Changesets/Compare on pages",
  component: Page,
  args: { id: changesets.newsletter, search: {} },
  parameters: { layout: "fullscreen", fakeHost: compareHost(changesets.newsletter), previewSite: true },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

/** A changeset in review, at its first entry: changed in place, so both frames show its page. */
export const InReview: Story = {};

/** A page the changeset creates: Live now has a placeholder. */
export const NewPage: Story = { args: { search: { entry: ids.springHours } } };

/** A page the changeset moves: each frame at its own address. */
export const MovedPage: Story = { args: { search: { entry: ids.board } } };

/** Text and page: the diff beside one frame, with a Before/After toggle (the default for an entry that only changed text). */
export const TextAndPage: Story = { args: { search: { view: "both" } } };

/** The text alone, full height: the changed text leads and the pages are one choice away. */
export const TextOnly: Story = { args: { search: { view: "text" } } };

/** Frames drawn at a phone's width on a wide screen. */
export const PhoneWidth: Story = { args: { search: { device: "phone" } } };

/** On a phone: the entry and the page as two selects above one frame, drawn at a phone's width. */
export const OnAPhone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };

/** Flip chosen on a wide screen: one frame, with Live now and With this changeset, and F to flip. */
export const Flipped: Story = { globals: { viewport: { value: "tablet", isRotated: false } } };

/** An open changeset Ola may not approve: no decision in the bar. */
export const OpenNotInReview: Story = { args: { id: changesets.april }, parameters: { fakeHost: compareHost(changesets.april) } };

/**
 * A published changeset (M24-B2): Before this changeset and As it published it, when and by whom in the bar, Looked at ticks,
 * at an entry published again since (the note says After still shows this changeset's version).
 */
export const Published: Story = { args: { id: changesets.published }, parameters: { fakeHost: publishedCompareHost() } };

/** A page a published changeset created: Before this changeset has a placeholder. */
export const PublishedCreated: Story = { args: { id: changesets.published, search: { entry: ids.springHours } }, parameters: { fakeHost: publishedCompareHost() } };

/** A page a published changeset unpublished: As it published it has a placeholder naming its last address. */
export const PublishedUnpublished: Story = { args: { id: changesets.published, search: { entry: ids.readingRoom } }, parameters: { fakeHost: publishedCompareHost() } };

/** A page a published changeset moved: both sides at today's address, the note naming the old one. */
export const PublishedMoved: Story = { args: { id: changesets.published, search: { entry: ids.board } }, parameters: { fakeHost: publishedCompareHost() } };

/** An entry whose replaced version isn't in this database: Before shows it as published now, with a note. */
export const PublishedBeforeMissing: Story = { args: { id: changesets.published, search: { entry: ids.contact } }, parameters: { fakeHost: publishedCompareHost() } };

/** A site on an older preview package: the sides one at a time, each loaded alone, and a note to update its packages. */
export const OlderPackage: Story = { parameters: { previewSupport: "older" } };

/** A host without a preview site: nothing to compare. */
export const NoPreview: Story = { parameters: { previewSite: false } };

/**
 * Two sites, a page on the events site, which has no preview address here: the frames' place says so, with the key to set,
 * and the field changes stay below. (Each page is compared on its own site's preview address.)
 */
export const SiteWithoutPreview: Story = {
  args: { search: { site: "events", path: "/" } },
  parameters: { fakeHost: compareHost(changesets.newsletter, { twoSites: true }) },
};
