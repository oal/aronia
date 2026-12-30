// Covers: StatisticsPage.tsx, ToDo.tsx, Pages.tsx, Lists.tsx, Finding.tsx, parts.tsx, actions.tsx
import type { Meta, StoryObj } from "@storybook/react-vite";
import { statisticsHost } from "../../../testing/statisticsFixtures.js";
import { ids } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import type { MissingSearch, PagesSearch, PeriodSearch, SearchesSearch } from "../../model/statistics.js";
import { StatisticsMissingPage, StatisticsSearchesPage, StatisticsSourcesPage } from "./Lists.js";
import { StatisticsPagesPage } from "./Pages.js";
import { StatisticsLayout } from "./Statistics.js";
import { ToDoPage } from "./ToDo.js";

type Tab = { tab: "to-do" } | { tab: "pages"; search?: PagesSearch } | { tab: "searches"; search?: SearchesSearch } | { tab: "missing"; search?: MissingSearch } | { tab: "sources"; search?: PeriodSearch };

function Page({ at }: { at: Tab }) {
  const page =
    at.tab === "pages" ? <StatisticsPagesPage search={at.search ?? {}} /> : at.tab === "searches" ? <StatisticsSearchesPage search={at.search ?? {}} /> : at.tab === "missing" ? <StatisticsMissingPage search={at.search ?? {}} /> : at.tab === "sources" ? <StatisticsSourcesPage search={at.search ?? {}} /> : <ToDoPage />;
  const days = at.tab !== "to-do" ? at.search?.days : undefined;
  return (
    <StoryRouter path={`/statistics${at.tab === "to-do" ? "" : `/${at.tab}`}${days ? `?days=${days}` : ""}`} outlet={page}>
      <StatisticsLayout />
    </StoryRouter>
  );
}

/**
 * Statistics, on a host with the module: a tab for each list, all but To do over the period chosen. What a finding is,
 * and whose the numbers are to see, is the core's; the pages say it.
 */
const meta = {
  title: "Statistics/Statistics",
  component: Page,
  args: { at: { tab: "to-do" } },
  parameters: { fakeHost: statisticsHost() },
} satisfies Meta<typeof Page>;

export default meta;
type Story = StoryObj<typeof meta>;

/** What is worth a look, and beside it how much people read the site and AI fetches it. */
export const ToDo: Story = {};
export const NothingToDo: Story = { parameters: { fakeHost: statisticsHost({ empty: true }) } };
/** A grant that doesn't reach the whole site: the findings about its pages, without the site's numbers. */
export const Limited: Story = { parameters: { fakeHost: statisticsHost({ limited: true }) } };
/** Somebody who only reads: nothing to dismiss, create or redirect. */
export const ReadsOnly: Story = { parameters: { fakeHost: statisticsHost({ readsOnly: true }) } };
/** Counting began within the period: the charts say since when, and nothing is compared. */
export const JustBegun: Story = { parameters: { fakeHost: statisticsHost({ since: 9 }) } };
export const NeverCounted: Story = { parameters: { fakeHost: statisticsHost({ neverCounted: true }) } };
export const OffInDevelopment: Story = { parameters: { fakeHost: statisticsHost({ off: "disabled" }) } };
export const RestoredCopy: Story = { parameters: { fakeHost: statisticsHost({ off: "restored" }) } };
/** Under All sites: one to choose. */
export const AllSites: Story = { parameters: { fakeHost: statisticsHost({ twoSites: true }) } };
/** Long words, long addresses, and markup somebody typed into the search field. */
export const LongText: Story = { parameters: { fakeHost: statisticsHost({ long: true }) } };
export const Phone: Story = { globals: { viewport: { value: "mobile2", isRotated: false } } };

export const Pages: Story = { args: { at: { tab: "pages" } } };
export const PagesFiltered: Story = { args: { at: { tab: "pages", search: { filter: "notUpdated", sort: "fetches", days: 90, entry: ids.contact, locale: "en" } } } };
export const PagesNone: Story = { args: { at: { tab: "pages", search: { filter: "falling" } } }, parameters: { fakeHost: statisticsHost({ empty: true }) } };
/** No counts of each kind, and a first part with nothing the person may see. */
export const PagesLimited: Story = { args: { at: { tab: "pages" } }, parameters: { fakeHost: statisticsHost({ limited: true, reach: true }) } };
export const PagesPartsOff: Story = { args: { at: { tab: "pages" } }, parameters: { fakeHost: statisticsHost({ partsOff: ["people", "bots"] }) } };
export const PagesLongText: Story = { args: { at: { tab: "pages" } }, parameters: { fakeHost: statisticsHost({ long: true }) } };

export const Searches: Story = { args: { at: { tab: "searches" } } };
/** Opened from a finding: the search it named is open. */
export const SearchesFewClicks: Story = { args: { at: { tab: "searches", search: { filter: "fewClicks", term: "meeting room" } } } };
export const SearchesNone: Story = { args: { at: { tab: "searches" } }, parameters: { fakeHost: statisticsHost({ empty: true }) } };
export const SearchesOff: Story = { args: { at: { tab: "searches" } }, parameters: { fakeHost: statisticsHost({ partsOff: ["search"] }) } };
export const SearchesLongText: Story = { args: { at: { tab: "searches" } }, parameters: { fakeHost: statisticsHost({ long: true }) } };
/** The address typed by somebody whose grant doesn't reach the whole site: the core's refusal. */
export const SearchesRefused: Story = { args: { at: { tab: "searches" } }, parameters: { fakeHost: statisticsHost({ limited: true }) } };

export const Missing: Story = { args: { at: { tab: "missing" } } };
export const MissingForBots: Story = { args: { at: { tab: "missing", search: { by: "bots" } } } };
export const MissingNone: Story = { args: { at: { tab: "missing" } }, parameters: { fakeHost: statisticsHost({ empty: true }) } };
export const MissingLongText: Story = { args: { at: { tab: "missing" } }, parameters: { fakeHost: statisticsHost({ long: true }) } };

export const Sources: Story = { args: { at: { tab: "sources" } } };
export const SourcesNone: Story = { args: { at: { tab: "sources" } }, parameters: { fakeHost: statisticsHost({ empty: true }) } };
