import type { Meta, StoryObj } from "@storybook/react-vite";
import { useI18n } from "../i18n/i18n.js";
import { Badge, EmptyState, Panel, RelativeTime, StateBadge } from "./ui.js";

const minutesAgo = (n: number) => new Date(Date.now() - n * 60_000).toISOString();

function Rows() {
  return (
    <ul className="rows">
      <li className="row">
        <div className="row-main">
          <a className="row-title" href="#spring">
            Spring campaign
          </a>
          <span className="row-meta">
            Kari Nordmann · <RelativeTime value={minutesAgo(12)} />
          </span>
        </div>
        <div className="row-end">
          <StateBadge state="in_review" />
        </div>
      </li>
      <li className="row">
        <div className="row-main">
          <a className="row-title" href="#assistant">
            Assistant's edits
          </a>
          <span className="row-meta">
            Assistant for Ola · <RelativeTime value={minutesAgo(95)} />
          </span>
        </div>
        <div className="row-end">
          <Badge tone="changeset">3 entries</Badge>
        </div>
      </li>
    </ul>
  );
}

const meta = {
  title: "Building blocks/Panel",
  component: Panel,
  args: { id: "panel-mine", title: "Your changesets", icon: "changesets", count: "2", children: <Rows /> },
} satisfies Meta<typeof Panel>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};
/** With a link to everything, in the admin's words. */
export const WithAction: Story = {
  render: function WithAction(args) {
    const { t } = useI18n();
    return (
      <Panel
        {...args}
        id="panel-review"
        title={t("home.review.title")}
        icon="review"
        className="panel-review"
        action={
          <a className="panel-link" href="#all">
            {t("home.viewAll")}
          </a>
        }
      />
    );
  },
};
/** Nothing to show: the panel says so. */
export const Empty: Story = {
  render: function Empty(args) {
    const { t } = useI18n();
    return (
      <Panel {...args} id="panel-scheduled" title={t("home.scheduled.title")} icon="clock" count={null}>
        <EmptyState icon="clock" title={t("home.scheduled.empty")} />
      </Panel>
    );
  },
};
