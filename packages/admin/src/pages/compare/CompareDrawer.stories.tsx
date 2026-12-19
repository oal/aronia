import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { CompareDrawer } from "./CompareDrawer.js";

function Drawer({ startOpen }: { startOpen: boolean }) {
  const [open, setOpen] = useState(startOpen);
  const [reviewed, setReviewed] = useState(false);
  return (
    <CompareDrawer title="Five ways to plan a small garden" type="Article" open={open} onOpen={setOpen} reviewed={reviewed} onReviewed={setReviewed}>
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
