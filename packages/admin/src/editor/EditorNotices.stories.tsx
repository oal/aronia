import type { Meta, StoryObj } from "@storybook/react-vite";
import { ScratchForm, formHost, type Scratch } from "../../testing/editorStory.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { FormNotices, StripNotices } from "./EditorNotices.js";

const scratch: Scratch = { fields: [{ key: "title", kind: "text", label: "Title", required: true }], values: { title: "Garden talk in April" } };

function Notices({ which }: { which: "moved" | "shared" | "outside" | "none" | "noPreview" }) {
  return (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={scratch}>
        {({ session, model, type }) =>
          which === "moved" ? (
            <StripNotices lease={{ status: "mine", holder: null }} onTakeOver={() => undefined} movedTo={{ id: "0195f3b0-0000-7000-8000-000000000901", title: "April programme" }} onDismissMoved={() => undefined} session={session} model={model} type={type} />
          ) : (
            <FormNotices reads={which === "noPreview" ? null : which} noPreviewOn={which === "noPreview" ? "main" : null} />
          )
        }
      </ScratchForm>
    </StoryRouter>
  );
}

/** What the person must know about the open entry: over the bar what is so now, at the top of the form what is always so. */
const meta = { title: "Editor/Notices", component: Notices, args: { which: "moved" }, parameters: { fakeHost: formHost(scratch) } } satisfies Meta<typeof Notices>;

export default meta;
type Story = StoryObj<typeof meta>;

export const MovedIntoAChangeset: Story = {};
export const SharedAcrossSites: Story = { args: { which: "shared" } };
export const OutsideLimits: Story = { args: { which: "outside" } };
export const ReadOnly: Story = { args: { which: "none" } };
export const NoPreview: Story = { args: { which: "noPreview" } };
