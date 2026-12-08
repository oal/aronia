import type { Meta, StoryObj } from "@storybook/react-vite";
import { AroniaError } from "@aronia-cms/client";
import { ids, libraryHost } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { MoveConfirmDialog, type MoveConfirmation, type PendingMove } from "./moveFlow.js";

const approval = new AroniaError({ title: "Approval required", status: 403, code: "refused", reason: "approvalRequired", detail: "Changes to published pages on this site need an approved changeset.", hint: "Make the move in a changeset and request a review.", fix: null, errors: [] });

function flowOf(state: "confirm" | "approval"): MoveConfirmation {
  const pending: PendingMove = {
    id: ids.hours,
    title: "Opening hours",
    input: { target: "shared", parent: ids.about },
    state,
    moved:
      state === "confirm"
        ? {
            routes: [
              { entry: ids.hours, locale: "en", from: "/opening-hours", to: "/about-us/opening-hours" },
              { entry: ids.hours, locale: "nb", from: "/nb/apningstider", to: "/nb/om-oss/apningstider" },
            ],
            total: 2,
          }
        : null,
    token: state === "confirm" ? "ct_move" : null,
    refusal: state === "approval" ? approval : null,
    error: null,
    busy: false,
  } as PendingMove;
  return { pending, run: async () => ({ kind: "cancelled" }), confirm: () => undefined, inChangeset: () => undefined, cancel: () => undefined };
}

function Confirm({ state }: { state: "confirm" | "approval" }) {
  return (
    <StoryRouter path="/content">
      <MoveConfirmDialog flow={flowOf(state)} />
    </StoryRouter>
  );
}

/**
 * Moving a published page in the shared draft changes the site at once: the core's dry run lists the addresses that
 * change, and the move waits for Move. Where such changes need approval, the refusal shows with Move in a new changeset.
 */
const meta = {
  title: "Content/Move confirmation",
  component: Confirm,
  args: { state: "confirm" },
  parameters: { fakeHost: libraryHost() },
} satisfies Meta<typeof Confirm>;

export default meta;
type Story = StoryObj<typeof meta>;

export const AddressesChange: Story = {};
export const NeedsApproval: Story = { args: { state: "approval" } };
