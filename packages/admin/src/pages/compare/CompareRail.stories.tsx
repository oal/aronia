import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState } from "react";
import { ComparePicker, CompareRail, type RailEntry, type RailPage, type TickWording } from "./CompareRail.js";

const entries: RailEntry[] = [
  { id: "a", title: "Five ways to plan a small garden", meta: "Article · 4 fields", badges: [], fingerprint: "en@3" },
  { id: "b", title: "Kari Nordmann", meta: "Author · 2 fields", badges: [], fingerprint: "-@2" },
  { id: "c", title: "About us", meta: "Page · Created", badges: [{ tone: "success", label: "New entry" }], fingerprint: "en@1" },
  { id: "d", title: "Composting in winter", meta: "Article · Unpublished", badges: [{ tone: "danger", label: "Taken down" }], fingerprint: "en@7" },
];

/** A published changeset's entries (M24-B2): changed again since, its before missing, moved, created, unpublished. */
const publishedEntries: RailEntry[] = [
  { id: "a", title: "Five ways to plan a small garden", meta: "Article · Changed", badges: [{ tone: "warning", label: "Changed again since" }], fingerprint: "changed,en@v7" },
  { id: "b", title: "Kari Nordmann", meta: "Author · Changed", badges: [{ tone: "neutral", label: "Before missing" }], fingerprint: "changed,-@v3" },
  { id: "e", title: "Contact", meta: "Page · Moved", badges: [{ tone: "neutral", label: "Moved" }], fingerprint: "moved,en@v4" },
  { id: "c", title: "Spring checklist", meta: "Article · Created", badges: [{ tone: "success", label: "New entry" }], fingerprint: "created,en@v1" },
  { id: "d", title: "Composting in winter", meta: "Article · Unpublished", badges: [{ tone: "danger", label: "Taken down" }], fingerprint: "unpublished,en@-" },
];

const pages: RailPage[] = [
  { key: "own", label: "/articles/small-garden", via: null },
  { key: "use:1", label: "/", via: "Welcome" },
  { key: "use:2", label: "/articles", via: "Articles" },
];

function Rail({ pagesShown, withoutPage, ticked, wording = "reviewed" }: { pagesShown: RailPage[] | null; withoutPage: number; ticked: string[]; wording?: TickWording }) {
  const [selected, setSelected] = useState("a");
  const [reviewed, setReviewed] = useState(new Set(ticked));
  const [current, setCurrent] = useState("own");
  return (
    <div className="compare-story-rail">
      <CompareRail
        entries={wording === "looked" ? publishedEntries : entries}
        selected={selected}
        onSelect={setSelected}
        reviewed={reviewed}
        wording={wording}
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

/** A published changeset (M24-B2): Looked at instead of Reviewed, and its notes as badges (changed again, before missing, moved, created, unpublished). */
export const Published: Story = { args: { ticked: ["e"], wording: "looked" } };

/** An entry on no page at all. */
export const OnNoPage: Story = { args: { pagesShown: [], withoutPage: 1 } };

function Picker({ ticked, wording = "reviewed" }: { ticked: string[]; wording?: TickWording }) {
  const [selected, setSelected] = useState("a");
  const [current, setCurrent] = useState("own");
  return <ComparePicker entries={wording === "looked" ? publishedEntries : entries} selected={selected} onSelect={setSelected} reviewed={new Set(ticked)} wording={wording} pages={pages} current={current} onPage={(page) => setCurrent(page.key)} />;
}

/** On a phone's screen the rail is two selects above the frames: the entry (reviewed ones said so) and the page. */
export const OnAPhone: Story = { args: { ticked: ["b"] }, render: (args) => <Picker ticked={args.ticked} />, globals: { viewport: { value: "mobile2", isRotated: false } } };

/** A published changeset's selects on a phone: Looked at. */
export const PublishedOnAPhone: Story = { args: { ticked: ["a"], wording: "looked" }, render: (args) => <Picker ticked={args.ticked} wording={args.wording ?? "reviewed"} />, globals: { viewport: { value: "mobile2", isRotated: false } } };
