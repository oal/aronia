import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { ComparePicker, CompareRail, type RailEntry, type RailPage } from "./CompareRail.js";

const entries: RailEntry[] = [
  { id: "a", title: "Five ways to plan a small garden", meta: "Article · 4 fields", badge: null, fingerprint: "en@3" },
  { id: "b", title: "Kari Nordmann", meta: "Author · 2 fields", badge: null, fingerprint: "-@2" },
  { id: "c", title: "About us", meta: "Page · Created", badge: { tone: "success", label: "New entry" }, fingerprint: "en@1" },
  { id: "d", title: "Composting in winter", meta: "Article · Unpublished", badge: { tone: "danger", label: "Taken down" }, fingerprint: "en@7" },
];

const pages: RailPage[] = [
  { key: "own", label: "/articles/small-garden", via: null },
  { key: "use:1", label: "/", via: "Welcome" },
  { key: "use:2", label: "/articles", via: "Articles" },
];

function Rail({ pagesShown, withoutPage, ticked }: { pagesShown: RailPage[] | null; withoutPage: number; ticked: string[] }) {
  const [selected, setSelected] = useState("a");
  const [reviewed, setReviewed] = useState(new Set(ticked));
  const [current, setCurrent] = useState("own");
  return (
    <div className="compare-story-rail">
      <CompareRail
        entries={entries}
        selected={selected}
        onSelect={setSelected}
        reviewed={reviewed}
        onReviewed={(entry, value) => setReviewed((r) => (value ? new Set([...r, entry.id]) : new Set([...r].filter((id) => id !== entry.id))))}
        pages={pagesShown}
        withoutPage={withoutPage}
        current={current}
        onPage={(page) => setCurrent(page.key)}
      />
    </div>
  );
}

/** The compare route's rail (M24): the changeset's entries with Reviewed ticks and progress, and the selected entry's pages. */
const meta = {
  title: "Changesets/Compare on pages/Rail",
  component: Rail,
  args: { pagesShown: pages, withoutPage: 0, ticked: [] },
} satisfies Meta<typeof Rail>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Fresh: Story = {};

/** Two of four reviewed, and the entry used by entries without a page. */
export const HalfwayThrough: Story = { args: { ticked: ["b", "c"], withoutPage: 2 } };

/** The selected entry's pages still being found. */
export const FindingPages: Story = { args: { pagesShown: null } };

/** An entry on no page at all. */
export const OnNoPage: Story = { args: { pagesShown: [], withoutPage: 1 } };

function Picker({ ticked }: { ticked: string[] }) {
  const [selected, setSelected] = useState("a");
  const [current, setCurrent] = useState("own");
  return <ComparePicker entries={entries} selected={selected} onSelect={setSelected} reviewed={new Set(ticked)} pages={pages} current={current} onPage={(page) => setCurrent(page.key)} />;
}

/** On a phone's screen the rail is two selects above the frames: the entry (reviewed ones said so) and the page. */
export const OnAPhone: Story = { args: { ticked: ["b"] }, render: (args) => <Picker ticked={args.ticked} />, globals: { viewport: { value: "mobile2", isRotated: false } } };
