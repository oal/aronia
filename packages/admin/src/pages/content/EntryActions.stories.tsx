import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import type { Handler } from "../../../testing/fakeHost.js";
import { ids, libraryHost } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { EntryActionDialog, type EntryAction } from "./EntryActions.js";


/** Each action's dry run: what it would change beyond the entry (its side effects), with a confirm token. */
const actions: Handler = (call) => {
  const path = new URL(call.path, "https://cms.example.com").pathname;
  const m = /\/entries\/[^/]+\/(unpublish|delete|restore|duplicate)$/.exec(path);
  if (!m) return libraryHost()(call);
  const sideEffects = m[1] === "delete" || m[1] === "unpublish" ? [{ kind: "routeRemoved", path: "/opening-hours" }, { kind: "redirectAdded", path: "/opening-hours" }] : [];
  return {
    status: 200,
    headers: { "aronia-confirm-token": "ct_action" },
    body: { entry: { id: ids.hours, type: "landingPage", locale: "en", sys: { site: "main", version: null, revision: 3, status: "published", title: "Opening hours", url: "/opening-hours", createdAt: "2026-01-01T00:00:00Z", updatedAt: "2026-11-01T00:00:00Z", publishedAt: "2026-11-01T00:00:00Z", firstPublishedAt: "2026-01-01T00:00:00Z", parent: ids.home }, fields: {} }, draft: null, changes: [], sideEffects, warnings: [], links: { preview: null, admin: null, live: null }, undo: null },
  };
};

function Action({ action }: { action: EntryAction }) {
  const [open, setOpen] = useState<EntryAction | null>(action);
  return (
    <StoryRouter path="/content">
      <EntryActionDialog action={open} entry={ids.hours} title="Opening hours" changeset={null} page onClose={() => setOpen(null)} onDone={() => setOpen(null)} />
    </StoryRouter>
  );
}

/**
 * A page's or entry's actions from the tree's and the lists' menus, each after its dry run: Unpublish… and Delete…
 * (with what they take off the site), Restore… and Duplicate….
 */
const meta = {
  title: "Content/Entry actions",
  component: Action,
  args: { action: "delete" },
  parameters: { fakeHost: actions },
} satisfies Meta<typeof Action>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Delete: Story = {};
export const Unpublish: Story = { args: { action: "unpublish" } };
export const Restore: Story = { args: { action: "restore" } };
export const Duplicate: Story = { args: { action: "duplicate" } };
