import type { Meta, StoryObj } from "@storybook/react-vite";
import { useMemo } from "react";
import { ScratchForm, formHost, SAMPLE_ID, type Scratch } from "../../../testing/editorStory.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { EditHere } from "./EditHere.js";
import { PreviewChannel } from "./link.js";

const scratch: Scratch = { fields: [{ key: "title", kind: "text", label: "Title", required: true }], values: { title: "Garden talk in April" } };

function Offered() {
  const channel = useMemo(() => new PreviewChannel(), []);
  const caret = { text: "Garden talk in April", nth: 0, at: 8, from: 7, to: 11 };
  return (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={scratch}>
        {({ model }) => (
          <EditHere offer={{ entry: SAMPLE_ID, locale: "en", path: "title", rect: null, word: { x: 120, y: 120, width: 40, height: 20 }, caret }} channel={channel} changeset={null} model={model} own onEdit={() => undefined} onClose={() => undefined} />
        )}
      </ScratchForm>
    </StoryRouter>
  );
}

/** Beside a word double-clicked while browsing: the way to its field in Edit. */
const meta = { title: "Editor/Preview/Edit here", component: Offered, parameters: { fakeHost: formHost(scratch) } } satisfies Meta<typeof Offered>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Editable: Story = {};
