import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { libraryHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { ListFiltersButton, ListPanel, PanelChoice, PanelSearch } from "./ListPanel.js";
import { Frame } from "./Shell.js";
import { PageHeader } from "./ui.js";

function Page() {
  const [text, setText] = useState("");
  const [show, setShow] = useState("all");
  const active = (text === "" ? 0 : 1) + (show === "all" ? 0 : 1);
  return (
    <>
      <PageHeader title="Branches" actions={<ListFiltersButton active={active} />} />
      <ListPanel
        name="Branches"
        active={active}
        onClear={() => {
          setText("");
          setShow("all");
        }}
        count="4 in the list"
      >
        <PanelSearch label="Search titles in this list" value={text} onChange={setText} />
        <PanelChoice
          label="Show"
          value={show}
          options={[
            { id: "all", label: "Everything" },
            { id: "open", label: "Open today" },
          ]}
          onChange={setShow}
        />
      </ListPanel>
    </>
  );
}

/** A list's filters in the panel, with the way back to the site's pages. */
const meta = {
  title: "Frame/List panel",
  component: Page,
  parameters: { layout: "fullscreen", fakeHost: libraryHost() },
  render: () => (
    <StoryRouter path="/content/types/article">
      <Frame>
        <Page />
      </Frame>
    </StoryRouter>
  ),
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Filters: Story = {};
