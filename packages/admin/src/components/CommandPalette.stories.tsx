import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { libraryHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { Find } from "./CommandPalette.js";

function FindBox({ initialOpen, initialText }: { initialOpen: boolean; initialText: string }) {
  const [finding, setFinding] = useState(initialOpen);
  const nothing = () => undefined;
  return <Find find={{ asked: 0, back: () => false, done: nothing, left: nothing }} finding={finding} onFinding={setFinding} onPick={nothing} onToday={nothing} initialText={initialText} />;
}

/** Find, the box at the top of the panel's Site tab (Ctrl/Cmd-K anywhere), and its results, which take the tab's place under it. */
const meta = {
  title: "Frame/Find",
  component: FindBox,
  tags: ["autodocs"],
  args: { initialOpen: false, initialText: "" },
  decorators: [
    (Story) => (
      <StoryRouter>
        <div className="story-site-tab">
          <Story />
        </div>
      </StoryRouter>
    ),
  ],
  parameters: { fakeHost: libraryHost() },
} satisfies Meta<typeof FindBox>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Closed: Story = {};

/** Open with nothing typed: the actions and the sections. */
export const Open: Story = { args: { initialOpen: true } };

/** Results for what is typed: pages, then other entries. */
export const WithResults: Story = { args: { initialOpen: true, initialText: "garden" } };

/** A changeset by its name. */
export const Changesets: Story = { args: { initialOpen: true, initialText: "newsletter" } };

/** Nothing has the words: it says so, and offers a new page with them as its title. */
export const Nothing: Story = { args: { initialOpen: true, initialText: "Poetry evening" } };

/** A pasted address. */
export const Address: Story = { args: { initialOpen: true, initialText: "https://library.example.com/opening-hours" } };

/** Two sites under All sites: each result with its site, and a shared entry marked Shared. */
export const AllSites: Story = { args: { initialOpen: true, initialText: "garden" }, parameters: { fakeHost: libraryHost({ twoSites: true }) } };

/** Two sites, the events site chosen: its entries and the shared ones (entries.search's `site`), shared ones marked. */
export const OneSiteChosen: Story = { args: { initialOpen: true, initialText: "garden" }, parameters: { fakeHost: libraryHost({ twoSites: true }), site: "events" } };
