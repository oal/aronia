// Covers: ScheduleFields.tsx
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { fireEvent, screen } from "storybook/test";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import type { Handler, Json } from "../../../testing/fakeHost.js";
import { changesetHost, changesets, changesetView } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { AbandonDialog, EditDetailsDialog, RequestReviewDialog, ScheduleDialog } from "./ChangesetActions.js";

type View = AuthoringResult<"changesets.get">;

const viewOf = (id: string) => changesetView(id) as unknown as View;

/** The host's answer to a dry run of a time past what the person's roles from an identity provider last. */
function rolesLapse(id: string): Handler {
  const base = changesetHost(id);
  return (call) => {
    if (!call.path.split("?")[0]?.endsWith("/schedule")) return base(call);
    const warnings: Json = [{ code: "providerRolesLapse", path: null, message: "Your right to publish comes from Example SSO." }];
    return { status: 200, body: { ...(changesetView(id, {}) as { [key: string]: Json }), warnings }, headers: { "aronia-confirm-token": "act_example" } };
  };
}

type Which = "schedule" | "abandon" | "edit" | "review";

function Actions({ id, which }: { id: string; which: Which }) {
  const [open, setOpen] = useState(true);
  const view = viewOf(id);
  const close = () => setOpen(false);
  return (
    <StoryRouter path={`/changesets/${id}`}>
      <div className="story-narrow">
        {which === "schedule" ? <ScheduleDialog view={view} isOpen={open} onClose={close} onDone={close} /> : null}
        {which === "abandon" ? <AbandonDialog view={view} isOpen={open} onClose={close} /> : null}
        {which === "edit" ? <EditDetailsDialog view={view} isOpen={open} onClose={close} /> : null}
        {which === "review" ? <RequestReviewDialog view={view} isOpen={open} onClose={close} onDone={close} /> : null}
      </div>
    </StoryRouter>
  );
}

/**
 * The dialogs of a changeset's review: Schedule… (a date, a time and a named time zone, checked by a dry run as the time
 * settles), Abandon…, its title and description, and Ask for approval (an optional comment).
 */
const meta = {
  title: "Changesets/Dialogs",
  component: Actions,
  args: { id: changesets.april, which: "schedule" },
  parameters: { fakeHost: changesetHost(changesets.april) },
} satisfies Meta<typeof Actions>;

export default meta;
type Story = StoryObj<typeof meta>;

export const ScheduleDialogOpen: Story = { args: { which: "schedule" } };

/** With a time chosen by when the person's roles from an identity provider no longer count: what to do about it. */
export const ScheduleRolesLapse: Story = { args: { which: "schedule" }, parameters: { fakeHost: rolesLapse(changesets.april) } };

/** A date that doesn't exist (31 April): the browser gives the page an empty value, and the field says what to enter. */
export const ScheduleUnreadableDate: Story = {
  args: { which: "schedule" },
  play: async () => {
    const input = await screen.findByTestId<HTMLInputElement>("schedule-date");
    fireEvent.change(input, { target: { value: "" } });
    Object.defineProperty(input, "validity", { configurable: true, value: { badInput: true } });
    fireEvent.input(input);
    fireEvent.keyUp(input);
    fireEvent.blur(input);
    await screen.findByTestId("schedule-date-unreadable");
  },
};

export const AbandonDialogOpen: Story = { args: { which: "abandon" } };

export const EditDialogOpen: Story = { args: { which: "edit" } };

export const RequestReviewDialogOpen: Story = { args: { which: "review" } };
