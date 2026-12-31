import type { Meta, StoryObj } from "@storybook/react-vite";
import { useEffect } from "react";
import { formHost, ScratchForm, type Scratch } from "../../testing/editorStory.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import type { LeaseState } from "./lease.js";
import type { OpenForm } from "./leave.js";
import { LeaseNotice } from "./TakenOver.js";

const scratch: Scratch = { fields: [{ key: "summary", kind: "text", label: "Summary", multiLine: true }], values: { summary: "The talk is free." } };

const leaseOf = (status: "other" | "takenOver" | "arriving", client: string | null): LeaseState => ({
  status,
  holder: { actor: { kind: "user", id: "kari@example.com", client }, name: "Kari Nilsen", locale: null, layer: null, field: null, since: "2026-11-30T08:00:00Z", expiresAt: "2026-11-30T08:02:00Z" },
});

/** The form as someone else took over, with words typed after that where there are any. */
function Typed({ form, words, lease }: { form: OpenForm; words: boolean; lease: LeaseState }) {
  const { session } = form;
  useEffect(() => {
    session.setReadOnly(true, { at: "summary" });
    if (words) session.set("summary", "The talk is free, and there is coffee.");
    session.leaveField();
  }, [session, words]);
  return <LeaseNotice lease={lease} form={form} onTakeOver={() => undefined} />;
}

function Taken({ status, client, words }: { status: "other" | "takenOver" | "arriving"; client: string | null; words: boolean }) {
  return (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={scratch}>{(form) => <Typed form={form} words={words} lease={leaseOf(status, client)} />}</ScratchForm>
    </StoryRouter>
  );
}

/** Someone else has the edit lease: who, where the person's own last words are, and how to go on. */
const meta = { title: "Editor/Taken over", component: Taken, args: { status: "takenOver", client: null, words: true }, parameters: { fakeHost: formHost(scratch) } } satisfies Meta<typeof Taken>;

export default meta;
type Story = StoryObj<typeof meta>;

/** Words typed after someone took over: in the history, with Copy and Discard. */
export const WithWords: Story = {};
export const NothingWaits: Story = { args: { words: false } };
export const ByAnAgent: Story = { args: { client: "claude" } };
export const SomeoneElseHasIt: Story = { args: { status: "other", words: false } };
/** The person took over just now: the other one's last words are waited for, for some seconds at most. */
export const LastWordsArriving: Story = { args: { status: "arriving", words: false } };
