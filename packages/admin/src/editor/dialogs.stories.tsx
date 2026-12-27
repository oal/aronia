import type { Meta, StoryObj } from "@storybook/react-vite";
import { useEffect, useState } from "react";
import type { Handler, Json } from "../../testing/fakeHost.js";
import { SAMPLE_ID, ScratchForm, formHost, type Scratch } from "../../testing/editorStory.js";
import { ago, people } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { DiscardDialog } from "./Discard.js";
import { CheckpointDialog } from "./CheckpointDialog.js";
import { HistoryPanel } from "./History.js";
import { PublishEntryDialog } from "./PublishEntry.js";
import { LeaveDialog, WaitingNotice, type OpenForm } from "./leave.js";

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

/** What the dialogs ask the host: the publish and discard dry runs, the versions, a diff. */
function dialogHost(options: { approval?: boolean } = {}): Handler {
  return (call) => {
    const path = new URL(call.path, "https://cms.example.com").pathname;
    if (path === `${BASE}/entries/${SAMPLE_ID}/publish`) {
      if (options.approval)
        return { status: 403, body: { type: "about:blank", title: "Approval required", status: 403, code: "forbidden", reason: "approvalRequired", detail: "Publishing on this site needs an approved changeset.", hint: "Request a review." } };
      return {
        status: 200,
        headers: { "aronia-confirm-token": "ct_1" },
        body: { entry: { id: SAMPLE_ID, type: "sample", locale: null, sys: { site: "main", version: null, revision: 2, status: "changed", title: "Garden talk in April", url: null, createdAt: ago(9000), updatedAt: ago(5), publishedAt: ago(8000), firstPublishedAt: ago(8000), parent: null }, fields: {} }, draft: null, changes, sideEffects: [], warnings: [], links: { preview: null, admin: null, live: null }, undo: null },
      };
    }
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

type Which = "publish" | "request" | "discard" | "history" | "checkpoint" | "leave" | "waiting";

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
          which === "publish" || which === "request" ? (
            <PublishEntryDialog isOpen={open} onOpenChange={setOpen} session={session} target={target} model={model} type={type} title="Garden talk in April" onPublished={() => setOpen(false)} />
          ) : which === "discard" ? (
            <DiscardDialog isOpen={open} onOpenChange={setOpen} target={target} session={session} model={model} type={type} onDiscarded={() => setOpen(false)} />
          ) : which === "leave" ? (
            <LeaveDialog isOpen={open} kind="leave" forms={[{ session, model, type }]} onKeep={() => setOpen(false)} onDiscard={() => setOpen(false)} />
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
 * The entry editor's dialogs, each over an open form: Publish… (the dry run's changes, then publish), Request review (a
 * site that needs approval: a changeset is made for the request), Discard the draft (what goes, and the version kept),
 * Save a version, and leaving with typing that didn't arrive; and the drawer's History (versions and checkpoints, compare
 * and restore).
 */
const meta = {
  title: "Editor/Dialogs",
  component: Dialog,
  args: { which: "publish" },
  parameters: { fakeHost: formHost(scratch, dialogHost()) },
} satisfies Meta<typeof Dialog>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Publish: Story = {};

export const RequestReview: Story = { args: { which: "request" }, parameters: { fakeHost: formHost(scratch, dialogHost({ approval: true })) } };

export const Discard: Story = { args: { which: "discard" } };

export const History: Story = { args: { which: "history" } };

export const SaveAVersion: Story = { args: { which: "checkpoint" } };

/** Leaving with typing the host hasn't taken: Keep editing (the default), or copy what was typed and leave. */
export const Leave: Story = { args: { which: "leave" } };

/** An edit handed over from the full-screen preview that no form could take: what it holds, to copy or discard. */
export const Waiting: Story = { args: { which: "waiting" } };
