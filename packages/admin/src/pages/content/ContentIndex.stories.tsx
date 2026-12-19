import type { Meta, StoryObj } from "@storybook/react-vite";
import { useSite } from "../../app.js";
import { libraryHost } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { IndexNav, useContentModel } from "./ContentLayout.js";

function Index({ path }: { path: string }) {
  return (
    <StoryRouter path={path}>
      <IndexOf />
    </StoryRouter>
  );
}

function IndexOf() {
  const { model } = useContentModel();
  const { site, allSites } = useSite();
  if (!model || site === null) return null;
  return (
    <div className="story-index">
      <IndexNav model={model} site={allSites ? null : site} />
    </div>
  );
}

/**
 * The Content section's index, beside its pages: the page tree, each type's list grouped as the manifest's kinds group
 * them, the site's singletons (Site settings) and the menus by key.
 */
const meta = {
  title: "Content/Index",
  component: Index,
  args: { path: "/content" },
  parameters: { fakeHost: libraryHost() },
} satisfies Meta<typeof Index>;

export default meta;
type Story = StoryObj<typeof meta>;

/** On the page tree. */
export const PageTree: Story = {};

/** On a type's list. */
export const OnAList: Story = { args: { path: "/content/types/article" } };

/** Under All sites: Sites (the overview) and the types whose entries may be shared; where the site's own items went. */
export const AllSites: Story = { parameters: { fakeHost: libraryHost({ twoSites: true }) } };
