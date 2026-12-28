import type { Meta, StoryObj } from "@storybook/react-vite";
import { changesets, changesetHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { ApprovalNote } from "./WaitingForApproval.js";

function OverTheBar({ changeset, canWrite }: { changeset: string; canWrite: boolean }) {
  return (
    <StoryRouter path="/entries/sample">
      <div className="editor">
        <div className="editor-strip">
          <div className="editor-slot">
            <ApprovalNote changeset={changeset} canWrite={canWrite} />
          </div>
        </div>
      </div>
    </StoryRouter>
  );
}

const inIt = (id: string, options: Parameters<typeof changesetHost>[1] = {}) => ({ args: { changeset: id }, parameters: { workingIn: id, fakeHost: changesetHost(id, options) } });

/** Over the bar, for an entry whose changeset waits for approval or has it: who, since when, and what editing does meanwhile. */
const meta = { title: "Editor/Waiting for approval", component: OverTheBar, args: { changeset: changesets.readingHour, canWrite: true } } satisfies Meta<typeof OverTheBar>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The person asked. */
export const YouAsked: Story = inIt(changesets.readingHour);
/** Someone else asked, and this person may approve it. */
export const SomeoneAsked: Story = inIt(changesets.newsletter);
export const Approved: Story = inIt(changesets.newsletter, { state: "approved", approved: true });
/** An editor sent it back: what they said stays in sight while it is written again. */
export const SentBack: Story = inIt(changesets.april, { rejected: true });
export const ReadOnly: Story = { ...inIt(changesets.newsletter), args: { changeset: changesets.newsletter, canWrite: false } };
