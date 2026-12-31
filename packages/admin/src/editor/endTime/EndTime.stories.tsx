// Covers: EndRefusal.tsx, EndTimeDialog.tsx, EndTimeFields.tsx, EndTimes.tsx
import type { Meta, StoryObj } from "@storybook/react-vite";
import { accessOf, type Handler, type Json } from "../../../testing/fakeHost.js";
import { SAMPLE_ID, ScratchForm, formHost, type Scratch } from "../../../testing/editorStory.js";
import { approvers, changesetHost, changesets, ids } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { EndTimeDialog, type EndAsk } from "./EndTimeDialog.js";
import { EndFailedNotes } from "./EndTimes.js";

const scratch: Scratch = { fields: [{ key: "title", kind: "text", label: "Title", localized: true }], values: { title: "Garden talk in April" }, localized: true, sys: { status: "published" } };
const AT = "2031-05-01T07:00:00Z";

const names: { [entry: string]: string } = { [ids.hours]: "Opening hours", [ids.about]: "About us" };
const operations = ["access.mine", "entries.get", "entries.setPublishUntil", "entries.approvers", "changesets.create", "changesets.addEntry"];

/** `refuses`: what the dry run says no with; `asks`: the person may ask for approval; `approved`: the working-in changeset, approved. */
function endHost(refuses?: { reason: string; errors?: Json; extensions?: { [key: string]: Json } }, asks = true, approved: string | null = null): Handler {
  const base = formHost(scratch);
  const approvedHost = approved === null ? null : changesetHost(approved, { state: "approved", approved: true });
  return (call) => {
    const { pathname } = new URL(call.path, "https://library.example.com");
    if (approvedHost !== null && call.method === "GET" && pathname.endsWith(`/changesets/${approved}`)) return approvedHost(call);
    if (pathname.endsWith("/access")) return { status: 200, body: accessOf({ operations: asks ? [...operations, "changesets.requestReview"] : operations }) };
    const named = names[pathname.split("/").at(-1)!];
    if (named) return { status: 200, body: { id: ids.hours, type: "landingPage", locale: "en", sys: { site: "main", status: "published", title: named, revision: 1, locales: ["en"], leases: [] }, fields: {} } };
    if (pathname.endsWith("/entries/approvers")) return { status: 200, body: { approvers } };
    if (!pathname.endsWith("/publish-until")) return base(call);
    if (refuses) return { status: 422, body: { title: "No", status: 422, code: "validation", reason: refuses.reason, detail: "It can't.", hint: null, errors: refuses.errors ?? [], ...refuses.extensions } };
    return { status: 200, headers: { "aronia-confirm-token": "ct_1" }, body: {} };
  };
}

function Dialog({ ask, changeset }: { ask: EndAsk; changeset: string | null }) {
  return (
    <StoryRouter path="/entries/sample">
      <EndTimeDialog ask={ask} target={{ entry: SAMPLE_ID, locale: "en", changeset }} title="Garden talk in April" scope={{ locales: ["en", "nb"], whole: true, current: "en" }} onClose={() => undefined} onDone={() => undefined} onAsked={() => undefined} />
    </StoryRouter>
  );
}

/** When a live entry is taken off the site: setting it, changing it, cancelling it, and what the core says no to. */
const meta = { title: "Editor/End time", component: Dialog, args: { ask: { kind: "set" }, changeset: null }, parameters: { fakeHost: endHost() } } satisfies Meta<typeof Dialog>;

export default meta;
type Story = StoryObj<typeof meta>;

export const SetIt: Story = {};
export const ChangeIt: Story = { args: { ask: { kind: "change", locale: null, at: AT } } };
export const CancelIt: Story = { args: { ask: { kind: "cancel", locale: "nb", at: AT } } };

/** In an approved changeset: changing the end time means it has to be approved again. */
export const ChangeItInApproved: Story = {
  args: { ask: { kind: "change", locale: null, at: AT }, changeset: changesets.newsletter },
  parameters: { workingIn: changesets.newsletter, fakeHost: endHost(undefined, true, changesets.newsletter) },
};

/** In an approved changeset: cancelling the end time means it has to be approved again. */
export const CancelItInApproved: Story = {
  args: { ask: { kind: "cancel", locale: "nb", at: AT }, changeset: changesets.newsletter },
  parameters: { workingIn: changesets.newsletter, fakeHost: endHost(undefined, true, changesets.newsletter) },
};

/** A required reference that stays: named, linked, and what to do. */
export const ContentNeedsIt: Story = { parameters: { fakeHost: endHost({ reason: "referenced", errors: [ids.hours, ids.about].map((target, i) => ({ pointer: `/referrers/${i}`, code: "referenced", message: "", target, locale: "en" })) }) } };

/** Without its end time it would outlast what it needs. */
export const CannotBeCancelled: Story = { args: { ask: { kind: "cancel", locale: null, at: AT } }, parameters: { fakeHost: endHost({ reason: "publishUntilConflict", errors: [{ pointer: "/entry", code: "publishUntilConflict", message: "", entry: SAMPLE_ID, target: ids.about }], extensions: { entry: SAMPLE_ID, other: ids.about } }) } };

/** A scheduled request would no longer publish. */
export const BreaksARequest: Story = { parameters: { fakeHost: endHost({ reason: "breaksScheduled", extensions: { changeset: { id: ids.hours, title: "Summer opening hours", publishAt: "2031-06-01T07:00:00Z" } } }) } };

/** It goes the way publishing goes: somebody is asked. */
export const NeedsApproval: Story = { parameters: { fakeHost: endHost({ reason: "approvalRequired" }) } };

/** Somebody who may not ask is told who can help. */
export const CannotAsk: Story = { parameters: { fakeHost: endHost({ reason: "approvalRequired" }, false) } };

/** Over the bar: it should be gone by now. */
export const CouldNotBeTakenDown: Story = {
  parameters: { fakeHost: endHost() },
  render: () => (
    <StoryRouter path="/entries/sample">
      <ScratchForm scratch={scratch}>
        {() => (
          <div className="editor">
            <div className="editor-strip">
              <div className="editor-slot">
                <EndFailedNotes
                  failures={[{ locale: null, at: "2026-11-20T08:00:00Z", problem: { title: "No", reason: "liveChildren", errors: [{ pointer: "/children/0", code: "liveChildren", message: "", target: ids.hours, locale: "en" }] } }, { locale: "nb", at: "2026-11-21T08:00:00Z", problem: { title: "Something broke" } }]}
                  title="Garden talk in April"
                  onEnd={() => undefined}
                />
              </div>
            </div>
          </div>
        )}
      </ScratchForm>
    </StoryRouter>
  ),
};
