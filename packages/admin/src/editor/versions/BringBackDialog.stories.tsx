import type { Meta, StoryObj } from "@storybook/react-vite";
import { AroniaError } from "@aronia-cms/client";
import { useState } from "react";
import { BringBackDialog } from "./BringBackDialog.js";
import type { DifferingPart } from "./useEarlier.js";

const part = (id: string, locale: string | null, field: string, before: string, after: string, refused: unknown = null): DifferingPart => ({
  part: { id, number: 3, locale, current: false, made: true, first: false, changedFields: [field] },
  changes: [{ path: field, before, after }],
  refused,
});
const text = part("v1", "en", "summary", "Our gardener answers questions over coffee.", "Bring your questions about spring planting.");
const shared = part("v2", null, "place", "The orangery", "The old barn");
const labels: { [field: string]: string } = { summary: "Summary", place: "Place" };

function Asked({ parts }: { parts: readonly DifferingPart[] }) {
  const [open, setOpen] = useState(true);
  return <BringBackDialog isOpen={open} onOpenChange={setOpen} earlier={{ bringBack: () => undefined, others: ["nb"] }} parts={parts} when="1 December 2026, 09:00" fieldName={(field) => labels[field] ?? field} />;
}

/** Which parts of an earlier version to bring back: the language's text and the shared fields, which change the other languages too. */
const meta = { title: "Editor/Bring back", component: Asked, args: { parts: [text, shared] } } satisfies Meta<typeof Asked>;

export default meta;
type Story = StoryObj<typeof meta>;

export const TextAndSharedFields: Story = {};

export const SharedFieldsRefused: Story = {
  args: { parts: [text, { ...shared, refused: new AroniaError({ type: "about:blank", title: "Not allowed", status: 403, code: "refused", reason: "missingPermission", detail: "You may not change Place.", errors: [] } as unknown as ConstructorParameters<typeof AroniaError>[0]) }] },
};
