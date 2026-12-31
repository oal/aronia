import type { Meta, StoryObj } from "@storybook/react-vite";
import { AroniaError, type ProblemCode } from "@aronia-cms/client";
import { schemaHost } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { Loading, ProblemNotice } from "./Problem.js";
import { Button } from "./ui.js";

function problem(code: ProblemCode, status: number, reason: string | null, title: string, detail: string, hint: string | null): AroniaError {
  return new AroniaError({ type: "about:blank", title, status, code, reason, detail, hint, fix: null, errors: [] });
}

const meta = {
  title: "Building blocks/Problem",
  component: ProblemNotice,
  args: {
    error: problem("refused", 403, "approvalRequired", "Approval required", "This request needs an approval before it publishes.", "Ask for approval, then publish once it is approved."),
  },
} satisfies Meta<typeof ProblemNotice>;

export default meta;
type Story = StoryObj<typeof meta>;

/** A refusal: amber, the page's title for the reason, the host's detail and what to do. */
export const Refused: Story = {};
/** A conflict is a refusal too: something to decide. */
export const Conflict: Story = {
  args: { error: problem("conflict", 409, "contentChanged", "Content changed", "The request changed since you opened it.", "Look at the changes again, then publish.") },
};
/** Anything else is an error: red. */
export const Failure: Story = { args: { error: problem("unavailable", 0, "unreachable", "Unavailable", "The host can't be reached.", "Check your connection and try again.") } };
/** Not a problem from the host: the generic title and the error's message. */
export const UnexpectedError: Story = { args: { error: new Error("Failed to fetch") } };
/** A reason the admin explains in its own words (for the person, not the permission's name). */
export const ExplainedReason: Story = {
  args: { error: problem("refused", 409, "lastRoleManager", "Refused", "The last holder of roles.manage keeps it.", "Give roles.manage to someone else first.") },
};
/** The content model waits to be changed: the way to its plan. */
export const SchemaPending: Story = {
  render: (args) => (
    <StoryRouter>
      <ProblemNotice {...args} />
    </StoryRouter>
  ),
  args: { error: problem("unavailable", 503, "schemaPending", "Unavailable", "The content model's schema hasn't been applied to this database yet.", "Run 'schema.apply'.") },
  parameters: { fakeHost: schemaHost() },
};
export const WithAction: Story = {
  args: {
    error: problem("refused", 403, "stepUpRequired", "Confirm it's you", "Approving needs a fresh sign-in.", "Sign in again with your passkey."),
    children: (
      <div className="buttons">
        <Button variant="primary">Confirm it's you</Button>
      </div>
    ),
  },
};

/** A quiet loading line, announced politely. */
export const LoadingLine: Story = { render: () => <Loading label="Loading…" /> };
