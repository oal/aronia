import type { Meta, StoryObj } from "@storybook/react-vite";
import { useEffect } from "react";
import { formHost, ScratchForm, type Scratch } from "../../testing/editorStory.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { ClaimNote, WholeHeld } from "./ClaimNote.js";
import type { Claim } from "./claims.js";
import { FormSections } from "./Form.js";
import type { EditorSession } from "./session.js";

interface Props {
  status: Claim["status"];
  /** The client it is claimed through: an agent's, or none for a person at a form. */
  client?: string | null;
  /** The person wrote in the field after it went. */
  words?: boolean;
}

const base: Scratch = {
  fields: [
    { key: "title", kind: "text", label: "Title" },
    { key: "summary", kind: "text", label: "Summary", multiLine: true },
  ],
  values: { title: "Garden talk in April", summary: "The talk is free." },
};

const claimOf = ({ status, client = null }: Props): Claim => ({
  status,
  holder: { actor: { kind: "user", id: "kari@example.com", client }, name: "Kari Nilsen", locale: null, layer: null, field: "summary", since: "2026-11-30T08:00:00Z", expiresAt: "2026-11-30T08:02:00Z" },
});

/** The words typed as the field went, which wait there. */
function Typed({ session, claim }: { session: EditorSession; claim: Claim }) {
  useEffect(() => {
    session.setClaimed(new Map([["summary", claim.holder]]), "summary");
    session.set("summary", "The talk is free, and there is coffee.");
    session.leaveField();
  }, [session, claim]);
  return null;
}

function Claimed(props: Props) {
  const claim = claimOf(props);
  return (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={{ ...base, claims: new Map([["summary", claim]]) }}>
        {({ session, type }) => (
          <form className="editor-form story-form" aria-label="Sample" onSubmit={(e) => e.preventDefault()}>
            {props.words ? <Typed session={session} claim={claim} /> : null}
            <FormSections fields={type.fields} owner={{ type: "sample" }} />
          </form>
        )}
      </ScratchForm>
    </StoryRouter>
  );
}

/** Someone else has a field: the note under it says who, and offers to take over. The other fields take text. */
const meta = { title: "Editor/Claim note", component: Claimed, subcomponents: { ClaimNote }, args: { status: "other" }, parameters: { fakeHost: formHost(base) } } satisfies Meta<typeof Claimed>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Held: Story = {};
export const TakenOver: Story = { args: { status: "taken" } };
/** They took it over while the person wrote: the words stay, to copy or discard. */
export const WithUnsavedWords: Story = { args: { status: "taken", words: true } };
export const HeldByAnAgent: Story = { args: { client: "Claude" } };
/** The person took it over just now: the other one's last words are waited for, for some seconds at most. */
export const LastWordsArriving: Story = { args: { status: "arriving" } };
/** What needs all of the form, such as moving an item in a list, waits for everyone who has a field. */
export const TheWholeForm: Story = { render: () => <WholeHeld text="Kari Nilsen and Nora Berg must finish before you can change the order." onTakeOver={() => undefined} /> };
