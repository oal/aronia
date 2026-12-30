import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { ago, people } from "../../../testing/fixtures.js";
import type { SinceReview } from "./since.js";
import { SinceNote } from "./SinceNote.js";

function Note({ since }: { since: SinceReview }) {
  const [show, setShow] = useState(since.show);
  return <SinceNote since={{ ...since, show }} onShow={setShow} />;
}

const base: SinceReview = { kind: "rejected", by: people.nora as unknown as SinceReview["by"], at: ago(60 * 5), mine: true, same: false, removed: [], changed: new Set(["a", "b"]), show: "changed" };

/** After an earlier review: whose and when, how much changed since, and the choice to see only that or everything. */
const meta = { title: "Changesets/Changed since the review", component: Note, args: { since: base } } satisfies Meta<typeof Note>;

export default meta;
type Story = StoryObj<typeof meta>;

export const OnlyWhatChanged: Story = {};

/** Somebody else did it, so this person starts with everything. */
export const SomebodyElses: Story = { args: { since: { ...base, kind: "approved", mine: false, show: "all", removed: [{ entry: "c", title: "Winter opening hours" }, { entry: "d", title: null }] } } };

export const NothingChanged: Story = { args: { since: { ...base, same: true, changed: new Set(), show: "all" } } };

/** The content isn't what they read, and nothing here says where: they read all of it. */
export const NotKnownWhat: Story = { args: { since: { ...base, changed: new Set(), show: "all" } } };
