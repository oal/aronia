// Covers: ReviewActions.tsx, ReviewBar.tsx, ReviewEntries.tsx, ReviewFrames.tsx, ReviewHistory.tsx, ReviewPanel.tsx, ReviewProblems.tsx, ReviewMessage.tsx, Review.tsx (the review's parts, in its views here)
import type { Meta, StoryObj } from "@storybook/react-vite";
import { changesetView, changesets, compareHost, ids, publishedCompareHost } from "../../../testing/fixtures.js";
import type { Handler, Json } from "../../../testing/fakeHost.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { Frame } from "../../components/Shell.js";
import { ChangesetReview } from "../ChangesetReview.js";
import type { CompareSearch } from "../compare/search.js";
import { ReviewStrip } from "./ReviewBar.js";

function Page({ id, search }: { id: string; search: CompareSearch }) {
  return (
    <StoryRouter path={`/changesets/${id}`}>
      <Frame>
        <ChangesetReview id={id} search={search} />
      </Frame>
    </StoryRouter>
  );
}

/** The ways a review shows an entry: one page, two side by side, the text beside a page, or the text. */
const meta = {
  title: "Changesets/Review views",
  component: Page,
  args: { id: changesets.newsletter, search: {} },
  parameters: { layout: "fullscreen", fakeHost: compareHost(changesets.newsletter), previewSite: true },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

/** What a page refers to and won't be on the site is named, where the approval is given. */
export const RefersToWhatIsntLive: Story = { parameters: { fakeHost: compareHost(changesets.newsletter, { notLive: true }) } };

/** A picture in it has no description: a reminder that stops nobody. */
export const PictureWithoutADescription: Story = { parameters: { fakeHost: compareHost(changesets.newsletter, { withoutText: true }) } };

/** Sent back before by the person looking: only what changed since shows, from what they read. */
export const OnlyWhatChangedSince: Story = { parameters: { fakeHost: compareHost(changesets.newsletter, { since: "mine" }) } };

/** With a page on a site the person can't read: who can approve it is said where Approve would be. */
export const WithAPageTheyCantSee: Story = { parameters: { fakeHost: compareHost(changesets.newsletter, { unreadable: true }) } };

/** The same request before anyone has asked: somebody who sees all of it must ask for approval. */
export const AskedBySomebodyWhoSeesAll: Story = { parameters: { fakeHost: compareHost(changesets.newsletter, { unreadable: true, state: "open" }) } };

/** That page picked. */
export const APageTheyCantSee: Story = { args: { search: { entry: ids.board } }, parameters: { fakeHost: compareHost(changesets.newsletter, { unreadable: true }) } };

/** The same on a phone: what is left out is said first. */
export const OnlyWhatChangedSinceOnPhone: Story = { ...OnlyWhatChangedSince, globals: { viewport: { value: "mobile2", isRotated: false } } };

const incompleteProblem: Json = {
  title: "The entry can't be published",
  status: 422,
  code: "validation",
  reason: "requiredMissing",
  detail: "Label is required to publish in 'nb'.",
  hint: "Set the fields listed in 'errors' on the draft, then publish again.",
  fix: { operation: "changesets.removeEntry", input: { changeset: changesets.newsletter, entry: ids.gardenTalk, parts: ["nb"] } },
  errors: [{ pointer: "/fields/inputs/0/fields/label", code: "requiredMissing", message: "Label is required to publish in 'nb'.", entry: ids.gardenTalk, locale: "nb" }],
};

const incompleteLanguageHost: Handler = (call) => {
  const url = new URL(call.path, "https://cms.example.com");
  if (url.pathname.endsWith("/validate")) {
    return { status: 200, body: { valid: false, contentHash: "c0ffee", problem: incompleteProblem, problems: [{ entry: ids.gardenTalk, problem: incompleteProblem }], problemCount: 1, warnings: [] } };
  }
  if (/\/entries\/[^/]+\/remove$/.test(url.pathname)) return { status: 200, body: changesetView(changesets.newsletter) };
  return compareHost(changesets.newsletter)(call);
};

/** An incomplete language stops a matched list's request: the page offers the core's fix, taking that language out. */
export const IncompleteLanguage: Story = {
  args: { search: { entry: ids.gardenTalk } },
  parameters: { fakeHost: incompleteLanguageHost },
};

/** The same with everything: what is new since is marked. */
export const EverythingSinceMarked: Story = { args: { search: { show: "all", view: "both" } }, parameters: { fakeHost: compareHost(changesets.newsletter, { since: "mine" }) } };

/** A new entry as text: its values as they are, with nothing marked as added. */
export const NewEntryAsText: Story = { args: { search: { entry: ids.springHours, view: "text" } } };

/** When the entry comes off the site changes with it, for the whole entry and sooner for one language. */
export const EndTimeChanged: Story = { args: { search: { view: "text" } }, parameters: { fakeHost: compareHost(changesets.newsletter, { endTimes: true }) } };

/** Side by side: the page as it is and as it will be. */
export const SideBySide: Story = { args: { search: { view: "pages" } } };

/** A page the changeset creates: there is nothing to stand beside. */
export const NewPage: Story = { args: { search: { entry: ids.springHours } } };

/** A page the changeset moves: each frame at its own address. */
export const MovedPage: Story = { args: { search: { entry: ids.board } } };

/** Text and page: the diff beside one frame, with a Before/After toggle (the default for an entry that only changed text). */
export const TextAndPage: Story = { args: { search: { view: "both" } } };

/** The text alone, full height: the changed text leads and the pages are one choice away. */
export const TextOnly: Story = { args: { search: { view: "text" } } };

/** Frames drawn at a phone's width on a wide screen. */
export const PhoneWidth: Story = { args: { search: { device: "phone" } } };

/** One page, before or after, on a tablet. */
export const OnePage: Story = { globals: { viewport: { value: "tablet", isRotated: false } } };

/** Open, with its pages. */
export const OpenNotInReview: Story = { args: { id: changesets.april }, parameters: { fakeHost: compareHost(changesets.april) } };

/** A page a published changeset created: Before this changeset has a placeholder. */
export const PublishedCreated: Story = { args: { id: changesets.published, search: { entry: ids.springHours } }, parameters: { fakeHost: publishedCompareHost() } };

/** A page a published changeset unpublished: Published version has a placeholder naming its last address. */
export const PublishedUnpublished: Story = { args: { id: changesets.published, search: { entry: ids.readingRoom } }, parameters: { fakeHost: publishedCompareHost() } };

/** A page a published changeset moved: both sides at today's address, the note naming the old one. */
export const PublishedMoved: Story = { args: { id: changesets.published, search: { entry: ids.board } }, parameters: { fakeHost: publishedCompareHost() } };

/** An entry whose replaced version isn't in this database: Before shows it as published now, with a note. */
export const PublishedBeforeMissing: Story = { args: { id: changesets.published, search: { entry: ids.contact } }, parameters: { fakeHost: publishedCompareHost() } };

/** A site on an older preview package: the sides one at a time, each loaded alone, and a note to update its packages. */
export const OlderPackage: Story = { parameters: { previewSupport: "older" } };

/** A host without a preview site: the changes as text. */
export const NoPreview: Story = { parameters: { previewSite: false } };

/**
 * Two sites, a page on the events site, which has no preview address here: the changes show as
 * text, with the key to set.
 */
export const SiteWithoutPreview: Story = {
  args: { search: { site: "events", path: "/" } },
  parameters: { fakeHost: compareHost(changesets.newsletter, { twoSites: true }) },
};

/** A phone's strip over the bar: from change to change, and one press to swap sides. */
export const Strip: Story = {
  render: () => (
    <ReviewStrip
      steps={{ index: 0, count: 4, before: false, after: true, onMove: () => undefined, hints: false }}
      shows={{ side: { shown: "after", labels: { before: "Live now", after: "With this request" }, onSide: () => undefined }, view: "page", views: ["page", "text"], onView: () => undefined }}
    />
  ),
};

/** On a phone: what the writer said, and the way to send it back, over the page. */
export const PhoneWithMessage: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };

/** Sent back: what the editor said, at the head of the panel. */
export const SentBack: Story = { args: { id: changesets.april }, parameters: { fakeHost: compareHost(changesets.april, { rejected: true }) } };

/** Over an earlier version: one page, as itself or as text. */
export const StripOfOnePage: Story = {
  render: () => <ReviewStrip steps={{ index: 1, count: 4, before: true, after: true, onMove: () => undefined, hints: false }} shows={{ side: null, view: "page", views: ["page", "text"], onView: () => undefined }} />,
};
