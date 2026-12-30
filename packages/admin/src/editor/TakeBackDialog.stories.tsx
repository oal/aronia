import type { Meta, StoryObj } from "@storybook/react-vite";
import type { Handler, Json } from "../../testing/fakeHost.js";
import { ScratchForm, formHost, type Scratch } from "../../testing/editorStory.js";
import { changesetHost, changesets, changesetView, ids } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { TakeBackDialog } from "./TakeBackDialog.js";

const scratch: Scratch = { fields: [{ key: "title", kind: "text", label: "Title" }], values: { title: "Garden talk in April" } };

/** `more`: the request has other entries too. */
const host = (more: boolean, warnings: Json = []): Handler => {
  const base = changesetHost(changesets.newsletter);
  const view = changesetView(changesets.newsletter) as { [key: string]: Json };
  const record = { ...view, entries: (view["entries"] as { id: string }[]).filter((e) => more || e.id === ids.gardenTalk) as Json };
  return (call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    if (path.endsWith("/remove")) return { status: 200, headers: { "aronia-confirm-token": "ct_remove" }, body: { ...record, warnings } };
    if (path.endsWith(`/changesets/${changesets.newsletter}`)) return { status: 200, body: record };
    if (path.endsWith("/references")) return { status: 200, body: { items: [], next: null } };
    return base(call);
  };
};

function Open() {
  return (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={scratch}>
        {({ model }) => <TakeBackDialog changeset={changesets.newsletter} entry={ids.gardenTalk} title="Garden talk in April" model={model} neverLive={false} saved={async () => true} onOut={async () => undefined} onClose={() => undefined} />}
      </ScratchForm>
    </StoryRouter>
  );
}

/** Taking an article back from a request for approval: its edits go to the shared draft again. */
const meta = { title: "Editor/Take back", component: Open, parameters: { fakeHost: formHost(scratch, host(false)) } } satisfies Meta<typeof Open>;

export default meta;
type Story = StoryObj<typeof meta>;

export const OneEntry: Story = {};
/** What isn't ticked still waits. */
export const WithOthers: Story = { parameters: { fakeHost: formHost(scratch, host(true)) } };
