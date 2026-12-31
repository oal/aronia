// Covers: UsedBy.tsx
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import type { Handler } from "../../../testing/fakeHost.js";
import { changesets, ids } from "../../../testing/fixtures.js";
import { useIds, useOf, usedHost, type UsedOptions } from "../../../testing/usesFixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { EntryActionDialog, type EntryAction } from "./EntryActions.js";


/** Each action's dry run: what it would change beyond the entry (its side effects), with a confirm token. */
const actions: Handler = (call) => {
  const path = new URL(call.path, "https://cms.example.com").pathname;
  const m = /\/entries\/[^/]+\/(unpublish|delete|restore|duplicate)$/.exec(path);
  if (!m) return usedHost()(call);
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

const [garden, about, home, news, board] = useIds;

/** A story of what uses the entry. */
function used(options: UsedOptions, action: EntryAction = "delete"): Story {
  return { args: { action }, parameters: { fakeHost: usedHost(options) } };
}

/** Used on pages that are on the site, as a picture and as a link in a text, and in a draft: what happens to each. */
export const DeleteInUse = used({ uses: [useOf(garden, "Garden talk in April"), useOf(about, "About us", { kind: "richTextLink" }), useOf(home, "Home", { published: false })] });
export const UnpublishInUse = used({ uses: [useOf(garden, "Garden talk in April"), useOf(home, "Home", { published: false })] }, "unpublish");
/** More than are linked. */
export const DeleteInUseByMany = used({ uses: useIds.map((id, i) => useOf(id, ["Garden talk in April", "About us", "Home", "News", "Board members"][i]!)) });
/** More than were read. */
export const DeleteInUseByCountless = used({ more: true, uses: useIds.map((id, i) => useOf(id, ["Garden talk in April", "About us", "Home", "News", "Board members"][i]!)) });
/** Published content must have it: the core refuses, and the dialog says which. */
export const DeleteRequired = used({ refused: true, uses: [useOf(garden, "Garden talk in April", { required: true }), useOf(news, "News")] });
/** What must have it is in a place the person can't read. */
export const DeleteRequiredOutOfSight = used({ refused: true });
/** Not known yet, and not known at all: it never says that nothing uses it. */
export const DeleteChecking = used({ reading: "waits" });
export const DeleteUnchecked = used({ reading: "fails" });

/** What must have it comes first, by its type where it has no title. */
export const DeleteRequiredUntitled = used({ refused: true, uses: [useOf(garden, "Garden talk in April"), useOf(about, "About us"), useOf(home, "Home"), useOf(board, null, { required: true })] });
/** There was more than it reads, and no use the person can see in what it read. */
export const DeleteUnfinished = used({ more: true });
/** Refused for something else: what uses it, without what would happen. */
export const DeleteRefusedOtherwise = used({ liveChildren: true, uses: [useOf(garden, "Garden talk in April")] });
/** Linked from a draft's text alone. */
export const DeleteLinkedInDraft = used({ uses: [useOf(garden, "Garden talk in April", { kind: "richTextLink", published: false })] });

/** In a request nothing happens before that is published. */
export const DeleteInRequest: Story = {
  render: () => (
    <StoryRouter path="/content">
      <EntryActionDialog action="delete" entry={ids.hours} title="Opening hours" changeset={changesets.april} onClose={() => undefined} onDone={() => undefined} />
    </StoryRouter>
  ),
  parameters: { fakeHost: usedHost({ uses: [useOf(garden, "Garden talk in April", { required: true }), useOf(board, "Board members")] }) },
};
