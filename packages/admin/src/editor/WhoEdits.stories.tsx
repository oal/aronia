import type { Meta, StoryObj } from "@storybook/react-vite";
import type { Handler } from "../../testing/fakeHost.js";
import { ids, libraryHost } from "../../testing/fixtures.js";
import { WhoEdits } from "./WhoEdits.js";

const lease = (name: string | null, id: string, locale: string | null, field: string | null = null) => ({ locale, layer: null, field, actor: { kind: "user", id }, name, since: "2026-06-20T10:00:00Z", expiresAt: "2026-06-20T10:02:00Z" });

const edited =
  (leases: ReturnType<typeof lease>[]): Handler =>
  (call) =>
    call.path.includes(`/entries/${ids.gardenTalk}`) ? { status: 200, body: { id: ids.gardenTalk, type: "eventPage", locale: "en", sys: { title: "Garden talk in April", leases }, fields: {} } } : undefined;

const library = libraryHost();
const withSchema =
  (leases: ReturnType<typeof lease>[]): Handler =>
  (call) =>
    edited(leases)(call) ?? library(call);

/** Who else is editing something, where the core warns that somebody is. */
const meta = {
  title: "Editor/Who edits",
  component: WhoEdits,
  args: { entries: [{ id: ids.gardenTalk, title: "Garden talk in April" }], layers: [null] },
} satisfies Meta<typeof WhoEdits>;

export default meta;
type Story = StoryObj<typeof meta>;

export const OneLanguage: Story = { parameters: { fakeHost: edited([lease("Kari Hansen", "kari", "nb")]) } };

export const Several: Story = { parameters: { fakeHost: edited([lease("Kari Hansen", "kari", null), lease("Nora Berg", "nora", "en")]) } };

/** A claim names its field. */
export const OneField: Story = { parameters: { fakeHost: withSchema([lease("Kari Hansen", "kari", "en", "summary")]) } };

/** They stopped before the lease was read. */
export const NobodyByNow: Story = { parameters: { fakeHost: edited([]) } };
