import type { Meta, StoryObj } from "@storybook/react-vite";
import type { Handler } from "../../testing/fakeHost.js";
import { libraryHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { ChangesetList, type ChangesetFilters } from "./ChangesetList.js";

function List({ filters }: { filters: ChangesetFilters }) {
  return (
    <StoryRouter path="/changesets">
      <ChangesetList filters={filters} />
    </StoryRouter>
  );
}

const never: Handler = (call) => (call.path.startsWith("/api/authoring/v1/changesets?") ? new Promise(() => undefined) : libraryHost()(call));
const broken: Handler = (call) =>
  call.path.startsWith("/api/authoring/v1/changesets?")
    ? { status: 503, body: { type: "about:blank", title: "Unavailable", status: 503, code: "unavailable", reason: "databaseUnavailable", detail: "The database didn't answer in time.", hint: "Try again in a moment." } }
    : libraryHost()(call);

/**
 * Every changeset the person can see, most recently changed first: its name (an agent's by its spark and who it works
 * for), its state as a token, who wrote to it and when. Filters for whose, state and kind live in the address; on a
 * phone they fold behind a Filters button that counts the active ones.
 */
const meta = {
  title: "Changesets/List",
  component: List,
  args: { filters: {} },
  parameters: { fakeHost: libraryHost() },
} satisfies Meta<typeof List>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};

/** Two sites under All sites: each changeset with the sites it touches. */
export const AllSites: Story = { parameters: { fakeHost: libraryHost({ twoSites: true }) } };

/** Two sites, the library's chosen: changesets that touch it (changesets.list's `site`). */
export const OneSiteChosen: Story = { parameters: { fakeHost: libraryHost({ twoSites: true }), site: "main" } };

/** Waiting for my review: the state filter follows (in review only). */
export const WaitingForMyReview: Story = { args: { filters: { show: "review" } } };

const behindMany: Handler = (call) =>
  call.path.startsWith("/api/authoring/v1/changesets?")
    ? { status: 200, body: { items: [], next: "more" } }
    : libraryHost()(call);

/** Waiting for my review with nothing in the latest pages: the list reads a few by itself, then offers Show more. */
export const NothingAmongTheLatest: Story = { args: { filters: { show: "review" } }, parameters: { fakeHost: behindMany } };

/** Filtered to nothing: the empty state says so, and Clear filters shows. */
export const FilteredToNothing: Story = { args: { filters: { state: "failed" } }, parameters: { fakeHost: libraryHost({ empty: true }) } };

/** No changesets yet. */
export const Empty: Story = { parameters: { fakeHost: libraryHost({ empty: true }) } };

/** While the list is read. */
export const Loading: Story = { parameters: { fakeHost: never } };

/** The host couldn't answer: the core's problem, as it comes. */
export const Unavailable: Story = { parameters: { fakeHost: broken } };

/** On a phone: rows as cards, the filters folded. */
export const Phone: Story = { args: { filters: { kind: "agent" } }, globals: { viewport: { value: "mobile2", isRotated: false } } };
