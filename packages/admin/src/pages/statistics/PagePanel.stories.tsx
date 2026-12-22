import type { Meta, StoryObj } from "@storybook/react-vite";
import { ids } from "../../../testing/fixtures.js";
import { statisticsHost } from "../../../testing/statisticsFixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { EntryStatisticsPanel, PagePanel } from "./PagePanel.js";

function Page({ entry, days = 28, title = null }: { entry: string; days?: 7 | 28 | 90; title?: string | null }) {
  return (
    <StoryRouter path="/statistics/pages">
      <PagePanel site="main" entry={entry} locale="en" days={days} title={title} />
    </StoryRouter>
  );
}

/** One page's numbers: people's reading with its publishes marked, what AI search has of it, and the searches that led to it. */
const meta = {
  title: "Statistics/Page panel",
  component: Page,
  args: { entry: ids.hours },
  parameters: { fakeHost: statisticsHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Default: Story = {};
export const OverAWeek: Story = { args: { days: 7 } };
/** No AI search bot has fetched it. */
export const NeverFetched: Story = { args: { entry: ids.news } };
export const NoCounts: Story = { parameters: { fakeHost: statisticsHost({ empty: true }) } };
export const Fails: Story = { args: { title: "Opening hours" }, parameters: { fakeHost: statisticsHost({ entry: "fails" }) } };

/** In the entry editor's Details tab: people's reading and AI's fetching each with a chart. */
export const InTheEditor: Story = {
  render: () => (
    <StoryRouter path={`/entries/${ids.hours}`}>
      <EntryStatisticsPanel site="main" entry={ids.hours} locale="en" />
    </StoryRouter>
  ),
};
