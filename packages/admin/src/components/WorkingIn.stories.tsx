import type { Meta, StoryObj } from "@storybook/react-vite";
import { useWorkingIn } from "../app.js";
import { changesets, libraryHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { WorkingInClosed, WorkingInLeft, WorkingInSwitch } from "./WorkingIn.js";

function InTheBar({ defaultOpen }: { defaultOpen: boolean }) {
  const { changeset } = useWorkingIn();
  return (
    <StoryRouter>
      <div className="app story-bar" data-layer={changeset ? "changeset" : "shared"}>
        <div className="stage-notes">
          <WorkingInClosed />
          <WorkingInLeft />
        </div>
        <div className="bar">
          <WorkingInSwitch defaultOpen={defaultOpen} />
        </div>
      </div>
    </StoryRouter>
  );
}

/**
 * The working-in switch, the changeset frame's handle: "Edits go to …", neutral in the shared draft and filled in the
 * changeset colour in a changeset. Its description says plainly where edits go.
 */
const meta = {
  title: "Frame/Working-in switch",
  component: InTheBar,
  args: { defaultOpen: false },
  parameters: { fakeHost: libraryHost() },
} satisfies Meta<typeof InTheBar>;

export default meta;
type Story = StoryObj<typeof meta>;

export const SharedDraft: Story = {};

export const InAChangeset: Story = { parameters: { workingIn: changesets.april } };

/** Someone else has it, for approval. */
export const WaitsForApproval: Story = { parameters: { workingIn: changesets.readingHour } };

/** An agent's changeset: named, with its spark. */
export const AgentsChangeset: Story = { parameters: { workingIn: changesets.claude } };

/** The changeset was scheduled meanwhile: the switch turns amber and a note over the bar says so, with the way back. */
export const NoLongerTakesEdits: Story = { parameters: { workingIn: changesets.summer } };

/**
 * The admin started in a changeset that has been published since: the tab is back in the shared draft, and a note
 * over the bar says so once.
 */
export const LeftAFinishedChangeset: Story = { parameters: { workingIn: changesets.published } };

/** Its menu: the shared draft, the open changesets (agents' with their spark), the current one's page, New changeset. */
export const MenuOpen: Story = { args: { defaultOpen: true }, parameters: { workingIn: changesets.april } };
