import type { Meta, StoryObj } from "@storybook/react-vite";
import { changesets, changesetHost, ids, people } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { ApprovalNote, SentNotes, useSentWork } from "./WaitingForApproval.js";

function OverTheBar({ changeset, canWrite }: { changeset: string; canWrite: boolean }) {
  return (
    <StoryRouter path="/entries/sample">
      <div className="editor">
        <div className="editor-strip">
          <div className="editor-slot">
            <ApprovalNote changeset={changeset} canWrite={canWrite} onTakeBack={() => undefined} />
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
/** A writer asked, who can't approve: who can is named. */
export const WriterAsked: Story = inIt(changesets.readingHour, { approve: false });
/** Someone else asked, and this person may approve it. */
export const SomeoneAsked: Story = inIt(changesets.newsletter);
export const Approved: Story = inIt(changesets.newsletter, { state: "approved", approved: true });
/** An editor sent it back: what they said stays in sight while it is written again. */
export const SentBack: Story = inIt(changesets.april, { rejected: true });
export const ReadOnly: Story = { ...inIt(changesets.newsletter), args: { changeset: changesets.newsletter, canWrite: false } };

/** The same entry open in the shared draft, where those changes aren't seen. */
function InTheSharedDraft({ canWrite, hasChanges = false }: { canWrite: boolean; hasChanges?: boolean }) {
  const target = { entry: ids.gardenTalk, locale: null, changeset: null };
  const work = useSentWork(target);
  return (
    <StoryRouter path="/entries/sample">
      <div className="editor">
        <div className="editor-strip">
          <div className="editor-slot">
            <SentNotes work={work} target={target} title="Garden talk in April" canWrite={canWrite} hasChanges={hasChanges} onUpdate={() => undefined} />
          </div>
        </div>
      </div>
    </StoryRouter>
  );
}

const beside = (id: string, title: string, options: Parameters<typeof changesetHost>[1] = {}): Story => {
  const host = changesetHost(id, options);
  const drafts = { changeset: { id, title, kind: "named", state: options.state ?? "in_review", owner: { ...people.ola } }, locale: null, revision: 2, changedFields: [], conflicts: 0, updatedBy: { ...people.ola }, updatedAt: "2026-12-01T09:00:00Z" };
  return {
    render: ({ canWrite }) => <InTheSharedDraft canWrite={canWrite} />,
    parameters: { fakeHost: ((call) => (new URL(call.path, "https://cms.example.com").pathname.endsWith("/drafts") ? { status: 200, body: { entry: ids.gardenTalk, items: [drafts] } } : host(call))) as typeof host },
  };
};

/** What the person asked about waits: the way back in is a button. */
export const YoursWaitsElsewhere: Story = beside(changesets.readingHour, "Reading hour for families", { approve: false });
/** Someone else's changes wait, and this person may approve them. */
export const WaitsElsewhere: Story = beside(changesets.newsletter, "Autumn newsletter");
/** Its changes go live by themselves. */
export const ScheduledElsewhere: Story = beside(changesets.summer, "Summer opening hours", { state: "scheduled" });
/** The draft has newer changes than what is scheduled. */
export const NewerThanScheduled: Story = { ...beside(changesets.summer, "Summer opening hours", { state: "scheduled" }), render: ({ canWrite }) => <InTheSharedDraft canWrite={canWrite} hasChanges /> };
