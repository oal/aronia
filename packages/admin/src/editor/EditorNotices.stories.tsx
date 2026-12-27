import type { Meta, StoryObj } from "@storybook/react-vite";
import { ScratchForm, formHost, type Scratch } from "../../testing/editorStory.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import type { LeaseState } from "./lease.js";
import { FormNotices, StripNotices } from "./EditorNotices.js";

const scratch: Scratch = { fields: [{ key: "title", kind: "text", label: "Title", required: true }], values: { title: "Garden talk in April" } };

const held: LeaseState = {
  status: "other",
  holder: { actor: { kind: "user", id: "kari@example.com", client: null }, name: "Kari Nilsen", locale: "en", layer: null, since: "2026-11-30T08:00:00Z", expiresAt: "2026-11-30T08:02:00Z" },
};

function Notices({ which }: { which: "held" | "shared" | "outside" | "none" | "noPreview" }) {
  return (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={scratch}>
        {({ session, model, type }) =>
          which === "held" ? (
            <StripNotices lease={held} onTakeOver={() => undefined} session={session} model={model} type={type} />
          ) : (
            <FormNotices reads={which === "noPreview" ? null : which} noPreviewOn={which === "noPreview" ? "main" : null} />
          )
        }
      </ScratchForm>
    </StoryRouter>
  );
}

/** What the person must know about the open entry: over the bar what is so now, at the top of the form what is always so. */
const meta = { title: "Editor/Notices", component: Notices, args: { which: "held" }, parameters: { fakeHost: formHost(scratch) } } satisfies Meta<typeof Notices>;

export default meta;
type Story = StoryObj<typeof meta>;

export const HeldBySomeoneElse: Story = {};
export const SharedAcrossSites: Story = { args: { which: "shared" } };
export const OutsideLimits: Story = { args: { which: "outside" } };
export const ReadOnly: Story = { args: { which: "none" } };
export const NoPreview: Story = { args: { which: "noPreview" } };
