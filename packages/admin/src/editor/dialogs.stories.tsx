import type { Meta, StoryObj } from "@storybook/react-vite";
import { useEffect, useState } from "react";
import type { Handler, Json } from "../../testing/fakeHost.js";
import { SAMPLE_ID, ScratchForm, formHost, type Scratch } from "../../testing/editorStory.js";
import { ago, people } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { DiscardDialog } from "./Discard.js";
import { CheckpointDialog } from "./CheckpointDialog.js";
import { HistoryPanel } from "./History.js";
import { LeaveDialog, UnfinishedDialog, WaitingNotice, type OpenForm } from "./leave.js";

const BASE = "/api/authoring/v1";

const scratch: Scratch = {
  fields: [
    { key: "title", kind: "text", label: "Title", required: true },
    { key: "summary", kind: "text", label: "Summary", multiLine: true, nullable: true },
    { key: "starts", kind: "instant", label: "Starts", required: true },
  ],
  values: { title: "Garden talk in April", summary: "Bring your questions about spring planting: our gardener answers them over coffee.", starts: "2027-04-21T16:00:00Z" },
};

const changes: Json[] = [
  { path: "summary", before: "Bring your questions about spring planting.", after: scratch.values["summary"] ?? null },
  { path: "starts", before: "2027-04-14T16:00:00Z", after: "2027-04-21T16:00:00Z" },
];

const version = (id: string, number: number, kind: string, reason: string | null, note: string | null, actor: Json, minutes: number, current = false): Json => ({
  id,
  number,
  locale: null,
  kind,
  reason,
  note,
  changeset: null,
  actor,
  createdAt: ago(minutes),
  parents: [],
  current,
});

/** What the dialogs ask the host: the discard's dry run, the versions, a diff. */
function dialogHost(): Handler {
  return (call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    if (path === `${BASE}/entries/${SAMPLE_ID}/drafts/discard`)
      return { status: 200, headers: { "aronia-confirm-token": "ct_2" }, body: { entry: SAMPLE_ID, target: { kind: "shared" }, parts: [{ locale: null, changedFields: ["summary", "starts"], conflicts: 0, checkpoint: null }], warnings: [] } };
    if (path === `${BASE}/entries/${SAMPLE_ID}/versions`)
      return {
        status: 200,
        body: {
          items: [
            version("0195f3b0-0000-7000-8000-0000000007c4", 9, "checkpoint", "autosave", null, people.ola, 40),
            version("0195f3b0-0000-7000-8000-0000000007c3", 8, "checkpoint", "manual", "Before the new summary", people.nora, 60 * 26),
            version("0195f3b0-0000-7000-8000-0000000007c2", 7, "published", null, null, people.nora, 60 * 24 * 6, true),
            version("0195f3b0-0000-7000-8000-0000000007c1", 4, "published", null, null, people.ola, 60 * 24 * 19),
          ],
          next: null,
        },
      };
    if (path === `${BASE}/entries/${SAMPLE_ID}/diff`) return { status: 200, body: { entry: SAMPLE_ID, type: "sample", from: "published", to: "draft", parts: [{ locale: null, before: true, after: true, changes }] } };
    if (path === `${BASE}/entries/${SAMPLE_ID}/events`)
      return { status: 200, body: { items: [{ id: "e1", type: "entry.published", changeset: null, actor: people.nora, at: ago(60 * 24 * 6), payload: {} }], next: null } };
    return undefined;
  };
}

type Which = "discard" | "history" | "checkpoint" | "leave" | "unfinished" | "waiting";

/** The notice over a form that has typing the host hasn't taken. */
function Waits({ form }: { form: OpenForm }) {
  const { session } = form;
  useEffect(() => session.set("summary", "Bring your questions about pruning."), [session]);
  return <WaitingNotice form={form} />;
}

function Dialog({ which }: { which: Which }) {
  const [open, setOpen] = useState(true);
  return (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={scratch}>
        {({ session, model, type, target }) =>
          which === "discard" ? (
            <DiscardDialog isOpen={open} onOpenChange={setOpen} target={target} session={session} model={model} type={type} onDiscarded={() => setOpen(false)} />
          ) : which === "leave" ? (
            <LeaveDialog isOpen={open} kind="leave" forms={[{ session, model, type }]} onKeep={() => setOpen(false)} onDiscard={() => setOpen(false)} />
          ) : which === "unfinished" ? (
            <UnfinishedDialog isOpen={open} onKeep={() => setOpen(false)} onDiscard={() => setOpen(false)} />
          ) : which === "waiting" ? (
            <Waits form={{ session, model, type, title: "Garden talk in April" }} />
          ) : which === "history" ? (
            <div className="editor-drawer-panel" data-testid="history">
              <HistoryPanel target={target} entryType="sample" session={session} readOnly={false} onRestored={() => setOpen(false)} onReread={() => undefined} />
            </div>
          ) : (
            <CheckpointDialog isOpen={open} onOpenChange={setOpen} session={session} onDone={() => setOpen(false)} />
          )
        }
      </ScratchForm>
    </StoryRouter>
  );
}

/**
 * The entry editor's dialogs, each over an open form: Discard the draft (what goes, and the version kept), the drawer's History
 * (versions and checkpoints, compare and restore), Save a version, and leaving with typing that didn't arrive.
 * Publishing has stories of its own (PublishEntry.stories.tsx).
 */
const meta = {
  title: "Editor/Dialogs",
  component: Dialog,
  args: { which: "discard" },
  parameters: { fakeHost: formHost(scratch, dialogHost()) },
} satisfies Meta<typeof Dialog>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Discard: Story = {};

export const History: Story = { args: { which: "history" } };

export const SaveAVersion: Story = { args: { which: "checkpoint" } };

/** Leaving with typing the host hasn't taken: Keep editing (the default), or copy what was typed and leave. */
export const Leave: Story = { args: { which: "leave" } };

/** Leaving a field whose text isn't a value yet ("12x" in a number): Continue editing is the first answer. */
export const Unfinished: Story = { args: { which: "unfinished" } };

/** An edit handed over from the full-screen preview that no form could take: what it holds, to copy or discard. */
export const Waiting: Story = { args: { which: "waiting" } };
