import type { Meta, StoryObj } from "@storybook/react-vite";
import { ScratchForm, formHost, type Scratch } from "../../../testing/editorStory.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { AddressNeeds } from "./AddressNeeds.js";

const scratch: Scratch = {
  fields: [
    { key: "publishedOn", kind: "date", label: "Published on", nullable: true },
    { key: "slug", kind: "slug", label: "Address name", nullable: true },
  ],
  values: { publishedOn: null, slug: null },
};

function Notice({ ready }: { ready: boolean }) {
  return (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={scratch}>{({ type }) => <AddressNeeds type={type.key} fields={type.fields} ready={ready} onAt={() => undefined} onGone={() => undefined} />}</ScratchForm>
    </StoryRouter>
  );
}

/** The fields an article's address is made with, filled in where its page would show. A date has today at one press. */
const meta = { title: "Editor/Preview/Address needs", component: Notice, args: { ready: false }, parameters: { fakeHost: formHost(scratch) } } satisfies Meta<typeof Notice>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Missing: Story = {};
/** Everything is filled in, and the person may still be typing. */
export const Ready: Story = { args: { ready: true } };
