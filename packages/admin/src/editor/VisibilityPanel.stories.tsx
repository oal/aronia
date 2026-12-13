import type { Meta, StoryObj } from "@storybook/react-vite";
import { useMemo } from "react";
import { expect, userEvent, within } from "storybook/test";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useI18n } from "../i18n/i18n.js";
import { readForm } from "../model/form.js";
import { changesets, manifest, visibilityHost, visibilityIds } from "../../testing/fixtures.js";
import { RestrictedBadge, RestrictedMark, VisibilityPanel } from "./VisibilityPanel.js";

type Sys = AuthoringResult<"entries.get">["sys"];

function sysOf(changeset: string | null): Sys {
  const changed = changeset !== null;
  return {
    site: "main",
    visibility: changed ? ["members", "staff"] : ["public"],
    effectiveVisibility: [["members"]],
    visibilityChanged: changed,
    version: "v1",
    revision: 2,
    status: "published",
    title: "Reading circle",
    url: "/members/reading-circle",
    locales: ["en"],
    createdAt: "2026-11-01T08:00:00Z",
    updatedAt: "2026-11-29T09:00:00Z",
    publishedAt: "2026-11-02T08:00:00Z",
    firstPublishedAt: "2026-11-02T08:00:00Z",
    parent: visibilityIds.section,
    leases: [],
  };
}

/** The panel on a page under the members' section, as the editor's Details tab shows it. */
function Panel({ changeset = null }: { changeset?: string | null }) {
  const i18n = useI18n();
  const model = useMemo(() => readForm(manifest as Parameters<typeof readForm>[0], i18n.lang), [i18n.lang]);
  const type = model.types.get("landingPage")!;
  return (
    <div className="story-narrow">
      <VisibilityPanel sys={sysOf(changeset)} target={{ entry: visibilityIds.page, locale: "en", changeset }} model={model} type={type} onChanged={() => undefined} />
    </div>
  );
}

/**
 * Who may read an entry (docs/spec/13-admin.md#visibility-m20), in the editor's Details tab beside where the page sits:
 * its own visibility, what it inherits and from where ("Members, from /members"), its type's minimum and who reads it on
 * the site. Change… opens the choice; saving runs entries.setVisibility's dry run, applies a narrowing at once, and asks
 * before a widening, naming how many pages become readable by whom.
 */
const meta = {
  title: "Editor/Visibility",
  component: Panel,
  parameters: { fakeHost: visibilityHost() },
} satisfies Meta<typeof Panel>;

export default meta;
type Story = StoryObj<typeof meta>;

/** A public page under a members-only section: it inherits Members from /members. */
export const Inherited: Story = {};

/** In a changeset that changes it: marked like a drafted move. */
export const ChangedInAChangeset: Story = {
  args: { changeset: changesets.april },
  parameters: { fakeHost: visibilityHost({ changeset: changesets.april }), workingIn: changesets.april },
};

/** Without content.visibility: read-only, with why. */
export const ReadOnly: Story = { parameters: { fakeHost: visibilityHost({ readOnly: true }) } };

/** The choice: everyone, signed-in visitors, or some of the model's groups by their labels. */
export const Choosing: Story = {
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByTestId("visibility-change"));
    await expect(await within(document.body).findByTestId("visibility-dialog")).toBeTruthy();
  },
};

/** Making it public: the dry run widens, so the dialog asks first, naming the pages and who reads them. */
export const Widening: Story = {
  play: async ({ canvasElement }) => {
    await userEvent.click(await within(canvasElement).findByTestId("visibility-change"));
    const dialog = within(document.body);
    await userEvent.click(await dialog.findByRole("radio", { name: /Everyone|Alle/ }));
    await userEvent.click(await dialog.findByTestId("visibility-save"));
    await expect(await dialog.findByTestId("visibility-confirm")).toBeTruthy();
  },
};

function Marks() {
  const i18n = useI18n();
  const model = useMemo(() => readForm(manifest as Parameters<typeof readForm>[0], i18n.lang), [i18n.lang]);
  return (
    <div className="story-row">
      <span>
        Staff room <RestrictedMark requirements={[["staff"]]} model={model} />
      </span>
      <RestrictedBadge requirements={[["members"]]} model={model} />
      <RestrictedBadge requirements={[["members", "staff"], ["signedIn"]]} model={model} />
    </div>
  );
}

/** A restricted page's lock in the tree (its words for screen readers) and a restricted asset's badge in the media library. */
export const RestrictedMarks: StoryObj<typeof Marks> = { render: () => <Marks /> };
