import type { Meta, StoryObj } from "@storybook/react-vite";
import { bigSite, bigSiteHost } from "../../../testing/bigSite.js";
import { changesets } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { Frame } from "../../components/Shell.js";
import { useContentModel } from "./ContentLayout.js";
import type { ListSearch } from "./EntryList.js";
import { Section } from "./Section.js";

function Page({ under, search }: { under: string; search: ListSearch }) {
  return (
    <StoryRouter path="/content">
      <Frame>
        <SectionOf under={under} search={search} />
      </Frame>
    </StoryRouter>
  );
}

function SectionOf({ under, search }: { under: string; search: ListSearch }) {
  const { model } = useContentModel();
  return model ? <Section model={model} site="main" locale="en" under={bigSite.ids[under] ?? under} search={search} /> : null;
}

/** One long section of the page tree as a list: 2,140 pages to search, filter and sort, with New page in the bar. */
const meta = {
  title: "Content/Section",
  component: Page,
  args: { under: "Reading lists", search: {} },
  parameters: { layout: "fullscreen", fakeHost: bigSiteHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Long: Story = {};

export const Searched: Story = { args: { search: { q: "120", sort: "title" } } };

/** Its pages with edits, wherever in the section they are. */
export const Edited: Story = { args: { search: { status: "changed" } } };

/** Nothing has the words: cleared or found everywhere from here. */
export const NothingMatches: Story = { args: { search: { q: "greenhouse", mine: true } } };

export const InAChangeset: Story = { args: { under: "News" }, parameters: { workingIn: changesets.april } };

export const Empty: Story = { args: { under: "Music" } };
