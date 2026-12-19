import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { CompareDrawer } from "./CompareDrawer.js";
import { CompareNotes } from "./CompareNotes.js";
import type { TickWording } from "./CompareRail.js";

function Drawer({ startOpen, wording = "reviewed" }: { startOpen: boolean; wording?: TickWording }) {
  const [open, setOpen] = useState(startOpen);
  const [reviewed, setReviewed] = useState(false);
  return (
    <CompareDrawer title="Five ways to plan a small garden" type="Article" open={open} onOpen={setOpen} reviewed={reviewed} wording={wording} onReviewed={setReviewed}>
      <p>Title: Planning a small garden → Five ways to plan a small garden</p>
    </CompareDrawer>
  );
}

/** The compare route's drawer (M24): the selected entry's field changes, folded on request, with its Reviewed tick. */
const meta = {
  title: "Changesets/Compare on pages/Drawer",
  component: Drawer,
  args: { startOpen: true },
} satisfies Meta<typeof Drawer>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Open: Story = {};

export const Folded: Story = { args: { startOpen: false } };

/** A published changeset's drawer (M24-B2): Looked at instead of Reviewed. */
export const Published: Story = { args: { wording: "looked" } };

const ola = { kind: "user" as const, id: "0195f3b0-0000-7000-8000-00000000a0a1", client: null, name: "Ola Nordmann" };

/** The notes above a published changeset's frames: changed again since, the replaced version missing, and a move. */
export const Notes: Story = {
  render: () => (
    <CompareNotes entry={{ changedAgain: { by: ola, at: "2026-12-19T14:05:00Z" }, beforeMissing: true }} moved={{ from: "/contact", to: "/about/contact" }} />
  ),
};
