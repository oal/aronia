import type { Meta, StoryObj } from "@storybook/react-vite";
import type { Handler } from "../../../testing/fakeHost.js";
import { ago, changesets, inHours } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { PagePictures, PictureBudgetProvider, PicturesNote, type PicturePlace, type ShownOn } from "./PagePictures.js";

const ENTRY = "0195f3b0-0000-7000-8000-00000000e001";

/** Any preview token: the story's sample site shows one page whatever it is asked for. */
const tokens: Handler = (call) =>
  new URL(call.path, "https://cms.example.com").pathname === "/api/authoring/v1/preview-tokens"
    ? {
        status: 201,
        body: {
          token: { id: "t1", kind: "preview", name: "Preview", display: "arp_abc…", user: null, client: null, agent: false, scopes: [], roles: [], site: "main", createdAt: ago(1), expiresAt: inHours(0.25), lastUsedAt: null, revokedAt: null },
          secret: "arp_storybookpreviewtoken",
        },
      }
    : undefined;

function Pictures({ place, published = true, created = false, count = 1, shownOn = null }: { place: PicturePlace | null; published?: boolean; created?: boolean; count?: number; shownOn?: ShownOn | null }) {
  return (
    <StoryRouter path={`/changesets/${changesets.april}`}>
      <PictureBudgetProvider>
        <PicturesNote />
        {Array.from({ length: count }, (_, i) => (
          <PagePictures key={i} changeset={changesets.april} entry={`${ENTRY.slice(0, -1)}${i}`} title="Garden talk in April" published={published} place={place} created={created} shownOn={shownOn} />
        ))}
      </PictureBudgetProvider>
    </StoryRouter>
  );
}

/**
 * An entry's first page before and after the changeset, as small static frames (no stream, no overlay) on its changeset's
 * page; the pair opens the compare route at the entry. Live only on screen, at most three pairs at once: the rest wait as
 * placeholders.
 */
const meta = {
  title: "Changesets/Page pictures",
  component: Pictures,
  args: { place: { site: "main", locale: "en", before: "/garden-talk-in-april", after: "/garden-talk-in-april" } },
  parameters: { fakeHost: tokens, previewSite: true },
} satisfies Meta<typeof Pictures>;

export default meta;
type Story = StoryObj<typeof meta>;

export const BeforeAndAfter: Story = {};
/** A page the changeset created: nothing before it. */
export const NewPage: Story = { args: { place: { site: "main", locale: "en", before: null, after: "/garden-talk-in-april" }, created: true } };
/** Six entries: the first three on screen load, the others wait until they are scrolled to. */
export const ManyEntries: Story = { args: { count: 6 } };
/** A site on an older preview package: a note in place of the pictures (two frames of it in one tab would read one slot). */
export const OlderPackage: Story = { args: { count: 2 }, parameters: { previewSupport: "older" } };
/** An entry without a page of its own (an author): the first published page that shows it, labelled with that page's title. */
export const ShownOnAPage: Story = {
  args: { place: null, shownOn: { entry: "0195f3b0-0000-7000-8000-00000000e0ff", title: "Garden talk in April", site: "main", locale: "en", path: "/garden-talk-in-april" } },
};
