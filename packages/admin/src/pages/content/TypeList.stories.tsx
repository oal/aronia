// Covers: EntryList.tsx (the list, with its filters in the panel)
import type { Meta, StoryObj } from "@storybook/react-vite";
import { changesets, libraryHost } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import type { ListSearch } from "./EntryList.js";
import { useContentModel } from "./ContentLayout.js";
import { Frame } from "../../components/Shell.js";
import { TypeList } from "./TypeList.js";

function List({ type, search = {} }: { type: string; search?: ListSearch }) {
  return (
    <StoryRouter path={`/content/types/${type}`}>
      <Frame>
        <ListOf type={type} search={search} />
      </Frame>
    </StoryRouter>
  );
}

function ListOf({ type, search }: { type: string; search: ListSearch }) {
  const { model } = useContentModel();
  const def = model?.types.get(type);
  if (!model || !def) return null;
  return <TypeList model={model} type={def} search={search} />;
}

/** A type's entries: title, status per locale, coverage, who edited last and when, who has it open; sorts and filters. */
const meta = {
  title: "Content/Type list",
  component: List,
  args: { type: "article" },
  parameters: { layout: "fullscreen", fakeHost: libraryHost() },
} satisfies Meta<typeof List>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Articles: Story = {};

export const InAChangeset: Story = { parameters: { workingIn: changesets.april } };

/** With filters set: the panel counts what is left, and clears them. */
export const Filtered: Story = { args: { search: { q: "a", mine: true, sort: "title" } } };

/** On a phone the list comes first, and Filters says how many are set. */
export const OnPhone: Story = { ...Filtered, globals: { viewport: { value: "mobile2", isRotated: false } } };
