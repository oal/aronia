// Covers: ExtensionFieldEditor.tsx, runtime.tsx
import type { Meta, StoryObj } from "@storybook/react-vite";
import type { AdminExtensionConfig } from "../config.js";
import { ScratchForm, type Scratch } from "../../testing/editorStory.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { FormSections } from "../editor/Form.js";

// A script that never finishes loading: a data URL module waiting on a promise.
const WAITING: AdminExtensionConfig = {
  name: "week",
  api: 1,
  base: "data:text/javascript,",
  script: "await new Promise(() => {})",
  styles: [],
  editors: ["week"],
};

// Built for another API version: the admin falls back without loading it.
const OTHER_API: AdminExtensionConfig = { ...WAITING, api: 2 };

const scratch: Scratch = {
  fields: [{ key: "week", kind: "text", label: "Week", editor: "week/week", placeholder: "2026-W01", nullable: true }],
  values: { week: "2026-W01" },
};

function ExtensionField() {
  return (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={scratch}>
        {({ type }) => (
          <form className="editor-form story-form" aria-label="Sample" onSubmit={(event) => event.preventDefault()}>
            <FormSections fields={type.fields} owner={{ type: "sample" }} />
          </form>
        )}
      </ScratchForm>
    </StoryRouter>
  );
}

const meta = { title: "Extensions/Field editor", component: ExtensionField, parameters: { extensions: [WAITING] } } satisfies Meta<typeof ExtensionField>;

export default meta;
type Story = StoryObj<typeof meta>;

/** The extension is still loading: the loading indicator stands in the field and nothing is typeable. */
export const Loading: Story = {};

/** The extension cannot be used: the built-in editor takes over, saying so under the field. */
export const Fallback: Story = { parameters: { extensions: [OTHER_API] } };
