import type { Meta, StoryObj } from "@storybook/react-vite";
import { useMemo } from "react";
import type { Handler, Json } from "../../testing/fakeHost.js";
import { changesets, ids, libraryHost, manifest } from "../../testing/fixtures.js";
import { StoryRouter } from "../../testing/StoryRouter.js";
import { useI18n } from "../i18n/i18n.js";
import { readForm } from "../model/form.js";
import { UpdateScheduledDialog } from "./UpdateScheduled.js";

const AT = "2031-05-01T07:00:00Z";

function updateHost({ nothing = false, approvalRequired = false }: { nothing?: boolean; approvalRequired?: boolean } = {}): Handler {
  const library = libraryHost();
  return (call) => {
    if (!new URL(call.path, "https://library.example.com").pathname.endsWith("/update-scheduled")) return library(call);
    const asked = (call.body as { locales?: string[] }).locales;
    const taken: Json[] = nothing ? [] : [{ entry: ids.gardenTalk, locale: "en", fields: ["title", "summary"], replaced: ["summary"] }, ...(asked?.includes("nb") ? [{ entry: ids.gardenTalk, locale: "nb", fields: ["title"], replaced: [] }] : [])];
    const warnings: Json[] = nothing ? [{ code: "nothingToTake", path: null, message: "" }] : asked ? [] : [{ code: "localeLeftOut", path: null, message: "" }];
    return { status: 200, headers: { "aronia-confirm-token": "ct_1" }, body: { changeset: { id: changesets.summer, title: "Summer opening hours", state: approvalRequired ? "in_review" : "scheduled", publishAt: AT }, publishAt: AT, updated: !nothing, approvalRequired, taken, warnings } };
  };
}

function Dialog() {
  const { lang } = useI18n();
  const model = useMemo(() => readForm(manifest as Parameters<typeof readForm>[0], lang), [lang]);
  return (
    <StoryRouter path="/entries/sample">
      <UpdateScheduledDialog request={{ id: changesets.summer, title: "Summer opening hours" }} entry={ids.gardenTalk} title="Garden talk in April" locales={["en", "nb"]} type={model.types.get("eventPage")!} model={model} saved={async () => true} onClose={() => undefined} onUpdated={() => undefined} />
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
