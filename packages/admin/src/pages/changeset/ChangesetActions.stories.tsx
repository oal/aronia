// Covers: ScheduleFields.tsx
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import type { Handler, Json } from "../../../testing/fakeHost.js";
import { changesetHost, changesets, changesetView, type ChangesetOptions } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { AbandonDialog, ChangesetManage, EditDetailsDialog, RequestReviewDialog, ScheduleDialog } from "./ChangesetActions.js";

type View = AuthoringResult<"changesets.get">;

const viewOf = (id: string, options: ChangesetOptions = {}) => changesetView(id, options) as unknown as View;

/** The host's answer to a dry run of a time past what the person's roles from an identity provider last. */
function rolesLapse(id: string): Handler {
  const base = changesetHost(id);
  return (call) => {
    if (!call.path.split("?")[0]?.endsWith("/schedule")) return base(call);
    const warnings: Json = [{ code: "providerRolesLapse", path: null, message: "Your right to publish comes from Example SSO." }];
    return { status: 200, body: { ...(changesetView(id, {}) as { [key: string]: Json }), warnings }, headers: { "aronia-confirm-token": "act_example" } };
  };
}

type Which = "panel" | "schedule" | "abandon" | "edit" | "review";

function Actions({ id, which, options }: { id: string; which: Which; options?: ChangesetOptions }) {
  const [open, setOpen] = useState(true);
  const view = viewOf(id, options);
  const close = () => setOpen(false);
  return (
    <StoryRouter path={`/changesets/${id}`}>
      <div className="story-narrow">
        {which === "panel" ? <ChangesetManage view={view} /> : null}
        {which === "schedule" ? <ScheduleDialog view={view} isOpen={open} onClose={close} onDone={close} /> : null}
        {which === "abandon" ? <AbandonDialog view={view} isOpen={open} onClose={close} /> : null}
        {which === "edit" ? <EditDetailsDialog view={view} isOpen={open} onClose={close} /> : null}
        {which === "review" ? <RequestReviewDialog view={view} isOpen={open} onClose={close} onDone={close} /> : null}
      </div>
    </StoryRouter>
  );
}

/**
 * The changeset panel on a changeset's page: what can be done with it now, by its state and the person's rights
 * (hints only; the core decides every call), and the dialogs it opens: Schedule… (a date, a time and a named time zone,
 * the instant in the browser's zone too, checked by a dry run as the time settles), Abandon… (a danger confirmation),
 * Edit title and description, and Request review (an optional comment).
 */
const meta = {
  title: "Changesets/Changeset panel",
  component: Actions,
  args: { id: changesets.april, which: "panel" },
  parameters: { fakeHost: changesetHost(changesets.april) },
} satisfies Meta<typeof Actions>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Open: every action. */
export const Open: Story = {};

/** In review and waiting for a person's approval: Publish… disabled, and why beside it. */
export const WaitingForApproval: Story = {
  args: { id: changesets.newsletter },
  parameters: { fakeHost: changesetHost(changesets.newsletter, { needsApproval: true }) },
};

/** Scheduled: when it publishes, and Unschedule. */
export const Scheduled: Story = { args: { id: changesets.summer }, parameters: { fakeHost: changesetHost(changesets.summer) } };

/** Published: nothing left to do. */
export const Published: Story = { args: { id: changesets.published }, parameters: { fakeHost: changesetHost(changesets.published) } };

export const ScheduleDialogOpen: Story = { args: { which: "schedule" } };

/** With a time chosen by when the person's roles from an identity provider no longer count: what to do about it. */
export const ScheduleRolesLapse: Story = { args: { which: "schedule" }, parameters: { fakeHost: rolesLapse(changesets.april) } };

export const AbandonDialogOpen: Story = { args: { which: "abandon" } };

export const EditDialogOpen: Story = { args: { which: "edit" } };

export const RequestReviewDialogOpen: Story = { args: { which: "review" } };
