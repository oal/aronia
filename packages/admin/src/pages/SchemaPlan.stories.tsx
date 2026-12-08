import type { Meta, StoryObj } from "@storybook/react-vite";
import { planHash, schemaHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { SchemaPlan } from "./SchemaPlan.js";

function Page() {
  return (
    <StoryRouter path={`/schema/plans/${planHash}`}>
      <SchemaPlan hash={planHash} />
    </StoryRouter>
  );
}

/**
 * A schema plan waiting for approval (`/admin/schema/plans/{hash}`): each step the model change makes, whether it is
 * safe for readers, destructive, and how many entries it touches; Approve with a step-up.
 */
const meta = {
  title: "Changesets/Schema plan",
  component: Page,
  parameters: { fakeHost: schemaHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Waiting: Story = {};

export const Approved: Story = { parameters: { fakeHost: schemaHost({ approved: true }) } };

/** Applied already: nothing to approve. */
export const UpToDate: Story = { parameters: { fakeHost: schemaHost({ upToDate: true }) } };
