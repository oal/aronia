import type { Meta, StoryObj } from "@storybook/react-vite";
import { useMemo } from "react";
import { expect, screen, userEvent, waitFor } from "storybook/test";
import type { Handler, Json } from "../../testing/fakeHost.js";
import { changesets, ids, libraryHost, manifest, people } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { useI18n } from "../i18n/i18n.js";
import { readForm } from "../model/form.js";
import { UpdateScheduledDialog } from "./UpdateScheduled.js";

const AT = "2031-05-01T07:00:00Z";

function updateHost({ nothing = false, approvalRequired = false, leased = false, refuses }: { nothing?: boolean; approvalRequired?: boolean; leased?: boolean; refuses?: { reason: string; errors?: Json } } = {}): Handler {
  const library = libraryHost();
  return (call) => {
    if (!new URL(call.path, "https://library.example.com").pathname.endsWith("/update-scheduled")) return library(call);
    if (refuses) return { status: 409, body: { title: "Conflict", status: 409, code: "conflict", reason: refuses.reason, detail: "No.", hint: null, errors: refuses.errors ?? [] } };
    const asked = (call.body as { locales?: string[] }).locales;
    const taken: Json[] = nothing ? [] : [{ entry: ids.gardenTalk, locale: "en", fields: ["title", "summary"], replaced: ["summary"] }, ...(asked?.includes("nb") ? [{ entry: ids.gardenTalk, locale: "nb", fields: ["title"], replaced: [] }] : [])];
    const warnings: Json[] = nothing ? [{ code: "nothingToTake", path: null, message: "" }] : asked ? [] : [{ code: "localeLeftOut", path: null, message: "" }];
    if (leased) warnings.push({ code: "leasedBy", path: null, message: "Kari Hansen is editing this now." });
    return { status: 200, headers: { "aronia-confirm-token": "ct_1" }, body: { changeset: { id: changesets.summer, title: "Summer opening hours", state: approvalRequired ? "in_review" : "scheduled", publishAt: AT }, publishAt: AT, updated: !nothing, approvalRequired, taken, warnings } };
  };
}

function Dialog() {
  const { lang } = useI18n();
  const model = useMemo(() => readForm(manifest as Parameters<typeof readForm>[0], lang), [lang]);
  return (
    <StoryRouter path="/entries/sample">
      <UpdateScheduledDialog request={{ id: changesets.summer, title: "Summer opening hours" }} entry={ids.gardenTalk} title="Garden talk in April" locales={["en", "nb"]} type={model.types.get("eventPage")!} model={model} others={[{ id: changesets.april, state: "scheduled", changeset: null, layer: { title: "April programme", kind: "named", owner: people.ola }, drafts: [{ locale: "en", fields: ["summary"] }] }]} saved={async () => true} onClose={() => undefined} onUpdated={() => undefined} />
    </StoryRouter>
  );
}

/** The draft's newer changes, taken into the request that is scheduled already. */
const meta = { title: "Editor/Update what is scheduled", component: Dialog, parameters: { fakeHost: updateHost() } } satisfies Meta<typeof Dialog>;

export default meta;
type Story = StoryObj<typeof meta>;

/** What goes in, what it replaces, and a language that is left out. */
export const TakesIn: Story = {};
export const NothingNewer: Story = { parameters: { fakeHost: updateHost({ nothing: true }) } };
export const NeedsApprovalAgain: Story = { parameters: { fakeHost: updateHost({ approvalRequired: true }) } };
/** Somebody is still writing in the draft: said once the person goes on, before their text is taken in. */
export const SomeoneIsWriting: Story = {
  parameters: { fakeHost: updateHost({ leased: true }) },
  play: async () => {
    await waitFor(() => expect(screen.getByTestId<HTMLButtonElement>("update-confirm").disabled).toBe(false));
    await userEvent.click(screen.getByTestId("update-confirm"));
  },
};
/** Another request goes live first and changes the same field. */
export const AnotherGoesFirst: Story = { parameters: { fakeHost: updateHost({ refuses: { reason: "fieldConflict", errors: [{ pointer: "/fields/summary", code: "fieldConflict", message: "", entry: ids.gardenTalk, locale: "en" }] } }) } };
/** It went live while the dialog was open, or is no longer scheduled. */
export const NotScheduledAnyMore: Story = { parameters: { fakeHost: updateHost({ refuses: { reason: "changesetNotOpen" } }) } };
