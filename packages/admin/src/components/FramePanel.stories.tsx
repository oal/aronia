import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { assistantConfig, assistantHost } from "../../testing/assistantFixtures.js";
import { libraryHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import type { PanelTab } from "../model/panel.js";
import { AssistantProvider } from "../assistant/AssistantProvider.js";
import { useWaiting } from "../pages/today/reads.js";
import { FramePanel } from "./FramePanel.js";
import type { SectionPath } from "./sections.js";

function PanelAt(props: PanelArgs) {
  return (
    <StoryRouter path={props.path}>
      <AssistantProvider initial={{ open: props.tab === "assistant" }}>
        <Inside {...props} />
      </AssistantProvider>
    </StoryRouter>
  );
}

interface PanelArgs {
  path: string;
  tab: PanelTab;
  assistant: boolean;
  owner: SectionPath | null;
}

function Inside({ tab, assistant, owner }: PanelArgs) {
  const waiting = useWaiting(true);
  const [shown, setShown] = useState(tab);
  const tabs: PanelTab[] = assistant ? ["site", "today", "assistant"] : ["site", "today"];
  const nothing = () => undefined;
  return (
    <div className="app" data-panel="open">
      <div className="app-body">
        <FramePanel panel={{ open: true, beside: true, tab: shown, tabs, setOpen: nothing, select: setShown, restore: nothing, lend: nothing }} waiting={waiting} owner={owner} onClose={nothing} onPick={nothing} find={{ asked: 0, back: () => false, done: nothing, left: nothing }} taken={false} slotRef={() => null} />
      </div>
    </div>
  );
}

/** The panel: the site and its sections, today, the assistant where there is one, and at its foot the other sections and the person. */
const meta = {
  title: "Frame/Panel",
  component: PanelAt,
  args: { path: "/content", tab: "site", assistant: false, owner: null },
  parameters: { layout: "fullscreen", fakeHost: libraryHost({ twoSites: true }) },
} satisfies Meta<typeof PanelAt>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Site: Story = {};

/** On an entry's page: the section it belongs to is marked. */
export const OnAnEntry: Story = { args: { path: "/entries/e1", owner: "/content" } };

export const Today: Story = { args: { path: "/", tab: "today" } };

export const Assistant: Story = { args: { tab: "assistant", assistant: true }, parameters: { fakeHost: assistantHost(), assistant: assistantConfig } };
