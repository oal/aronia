import type { Meta, StoryObj } from "@storybook/react-vite";
import { changesets, libraryHost } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { useContentModel } from "./ContentLayout.js";
import { TypeList } from "./TypeList.js";

function List({ type }: { type: string }) {
  return (
    <StoryRouter path={`/content/types/${type}`}>
      <ListOf type={type} />
    </StoryRouter>
  );
}

function ListOf({ type }: { type: string }) {
  const { model } = useContentModel();
  const def = model?.types.get(type);
  if (!model || !def) return null;
  return <TypeList model={model} type={def} search={{}} />;
}

/** A type's entries: title, status per locale, coverage, who edited last and when, who has it open; sorts and filters. */
const meta = {
  title: "Content/Type list",
  component: List,
  args: { type: "article" },
  parameters: { fakeHost: libraryHost() },
} satisfies Meta<typeof List>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Articles: Story = {};

export const InAChangeset: Story = { parameters: { workingIn: changesets.april } };
