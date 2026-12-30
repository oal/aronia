// Covers: CompareFrame.tsx (in Changesets/Review views)
import type { Meta, StoryObj } from "@storybook/react-vite";
import { CompareNotes } from "./CompareNotes.js";

/** What a published changeset's review says of an entry over its page. */
const meta = {
  title: "Changesets/Notes on a published entry",
  component: CompareNotes,
  args: { entry: { changedAgain: { by: { kind: "user", id: "nora@example.com", client: null, name: "Nora Vik" }, at: "2026-11-30T10:00:00Z" }, beforeMissing: true }, moved: { from: "/board-members", to: "/about-us/board-members" } },
} satisfies Meta<typeof CompareNotes>;

export default meta;

export const All: StoryObj<typeof meta> = {};
