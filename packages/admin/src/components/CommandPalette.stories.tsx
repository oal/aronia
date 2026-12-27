import type { Meta, StoryObj } from "@storybook/react-vite";
import { libraryHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { useState } from "react";
import { CommandPalette, SearchButton } from "./CommandPalette.js";

function GlobalSearch({ initialOpen, initialText }: { initialOpen: boolean; initialText: string }) {
  const [open, setOpen] = useState(initialOpen);
  return (
    <>
      <SearchButton onPress={() => setOpen(true)} />
      <CommandPalette isOpen={open} onOpenChange={setOpen} initialText={initialText} />
    </>
  );
}

/** Global search: the panel's button, and the palette it opens (Ctrl/Cmd-K anywhere). */
const meta = {
  title: "Frame/Global search",
  component: GlobalSearch,
  args: { initialOpen: false, initialText: "" },
  decorators: [
    (Story) => (
      <StoryRouter>
        <div className="story-panel">
          <Story />
        </div>
      </StoryRouter>
    ),
  ],
  parameters: { fakeHost: libraryHost() },
} satisfies Meta<typeof GlobalSearch>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Button: Story = {};

/** Open with nothing typed: the actions and the sections. */
export const Open: Story = { args: { initialOpen: true } };

/** Open with results for what is typed. */
export const WithResults: Story = { args: { initialOpen: true, initialText: "garden" } };

/** Two sites under All sites: each result with its site, and a shared entry marked Shared. */
export const AllSites: Story = { args: { initialOpen: true, initialText: "garden" }, parameters: { fakeHost: libraryHost({ twoSites: true }) } };

/** Two sites, the events site chosen: its entries and the shared ones (entries.search's `site`), shared ones marked. */
export const OneSiteChosen: Story = { args: { initialOpen: true, initialText: "garden" }, parameters: { fakeHost: libraryHost({ twoSites: true }), site: "events" } };
