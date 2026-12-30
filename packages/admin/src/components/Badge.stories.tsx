import type { Meta, StoryObj } from "@storybook/react-vite";
import { useI18n } from "../i18n/i18n.js";
import { Icon } from "./icons.js";
import { Badge, EntryStatusBadge, StateBadge, useKindLabel, useStateLabel } from "./ui.js";

const meta = {
  title: "Building blocks/Badge",
  component: Badge,
  args: { tone: "neutral", children: "Not published" },
  argTypes: { tone: { control: "inline-radio", options: ["neutral", "accent", "changeset", "success", "warning", "danger"] }, children: { control: "text" } },
} satisfies Meta<typeof Badge>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Neutral: Story = {};
export const Accent: Story = { args: { tone: "accent", children: "Scheduled" } };
/** Where edits go: one teal for every changeset, with its dot. */
export const Changeset: Story = { args: { tone: "changeset", children: "Spring campaign" } };
export const Success: Story = { args: { tone: "success", children: "Published" } };
/** Attention: something to decide. */
export const Warning: Story = { args: { tone: "warning", children: "1 conflict" } };
export const Danger: Story = { args: { tone: "danger", children: "Failed" } };
export const WithIcon: Story = {
  args: {
    tone: "warning",
    children: (
      <>
        <Icon name="alert" />2 problems
      </>
    ),
  },
};

/** A changeset's every state (StateBadge, worded by useStateLabel). */
export const ChangesetStates: Story = {
  render: () => (
    <div className="buttons">
      {["open", "in_review", "approved", "scheduled", "publishing", "published", "failed", "abandoned", null].map((state) => (
        <StateBadge key={state ?? "unknown"} state={state} />
      ))}
    </div>
  ),
};

/** An entry's publishing status (EntryStatusBadge). */
export const EntryStatuses: Story = {
  render: () => (
    <div className="buttons">
      {["unpublished", "published", "changed"].map((status) => (
        <EntryStatusBadge key={status} status={status} />
      ))}
    </div>
  ),
};

/** The words for states and kinds (useStateLabel, useKindLabel), for places that aren't badges. */
export const Labels: Story = {
  render: function Labels() {
    const state = useStateLabel();
    const kind = useKindLabel();
    const { t } = useI18n();
    return (
      <dl className="story-labels">
        <dt>{t("nav.changesets")}</dt>
        <dd>{["open", "in_review", "approved", "scheduled", "published", "failed", "abandoned"].map(state).join(" · ")}</dd>
        <dt>Kinds</dt>
        <dd>{["named", "agent", "migration", "sync"].map(kind).join(" · ")}</dd>
      </dl>
    );
  },
};

/** Chips: a locale, a type, a count beside a name. */
export const Chips: Story = {
  render: () => (
    <div className="buttons">
      <span className="chip">EN</span>
      <span className="chip">NB</span>
      <span className="chip">Article</span>
    </div>
  ),
};
