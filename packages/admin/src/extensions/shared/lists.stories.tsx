// Stories for the extension API's list page: filters in the panel, a list without a search, and nothing matching.
import type { Meta, StoryObj } from "@storybook/react-vite";
import { useState, type ReactNode } from "react";
import type { AdminExtensionConfig } from "../../config.js";
import { Frame } from "../../components/Shell.js";
import { libraryHost } from "../../../testing/fixtures.js";
import { StoryRouter } from "../../../testing/StoryRouter.js";
import { SectionNameContext } from "../sections/context.js";
import { FilterChoice, ListPage, NothingMatches } from "./lists.js";

const BRANCHES: AdminExtensionConfig = {
  name: "branches",
  api: 1,
  base: "/admin/static/ext/branches/",
  script: "index-branches.js",
  styles: [],
  editors: [],
  section: { titles: { en: "Branches", nb: "Avdelinger" }, icon: "globe", operations: ["entries.find"] },
};

function InFrame({ children }: { children: ReactNode }) {
  return (
    <StoryRouter path="/branches">
      <Frame>
        <SectionNameContext.Provider value="branches">{children}</SectionNameContext.Provider>
      </Frame>
    </StoryRouter>
  );
}

const ALL = [
  { id: "central", name: "Central", open: true, show: "open" },
  { id: "north", name: "North", open: true, show: "open" },
  { id: "harbor", name: "Harbor", open: false, show: "closed" },
  { id: "uphill", name: "Uphill", open: false, show: "closed" },
] as const;

type Show = "all" | "open" | "closed";

function ListShow({ kind }: { kind: "filters" | "noSearch" | "nothing" }) {
  const [q, setQ] = useState(kind === "nothing" ? "nowhere" : "");
  const [show, setShow] = useState<Show>(kind === "nothing" ? "open" : "all");
  const rows =
    kind === "nothing"
      ? []
      : ALL.filter((row) => (show === "all" || row.show === show) && row.name.toLowerCase().includes(q.trim().toLowerCase()));
  const active = show === "all" ? 0 : 1;
  return (
    <InFrame>
      <ListPage
        title="Branches"
        description="Where the library has a desk."
        filters={{
          active,
          onClear: () => {
            setQ("");
            setShow("all");
          },
          count: { shown: rows.length, more: kind === "noSearch" },
          ...(kind === "noSearch"
            ? {}
            : { search: { label: "Search", value: q, onChange: (next: string) => setQ(next), testId: "branch-search" } }),
          children: (
            <FilterChoice
              label="Show"
              value={show}
              onChange={setShow}
              options={[
                { id: "all", label: "All", count: ALL.length },
                { id: "open", label: "Open", count: ALL.filter((row) => row.open).length },
                { id: "closed", label: "Closed", count: ALL.filter((row) => !row.open).length },
              ]}
            />
          ),
        }}
      >
        {rows.length === 0 ? (
          <NothingMatches icon="search" title="No branches match" />
        ) : (
          <table className="list" aria-label="Branches">
            <thead>
              <tr>
                <th scope="col">Branch</th>
                <th scope="col">Today</th>
              </tr>
            </thead>
            <tbody>
              {rows.map((row) => (
                <tr key={row.id}>
                  <td>{row.name}</td>
                  <td>{row.open ? "Open" : "Closed"}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </ListPage>
    </InFrame>
  );
}

const meta = {
  title: "Extensions/List page",
  component: ListShow,
  parameters: { layout: "fullscreen", fakeHost: libraryHost(), extensions: [BRANCHES] },
} satisfies Meta<typeof ListShow>;

export default meta;
type Story = StoryObj<typeof meta>;

/** A list with its search and main filter in the panel. */
export const Filters: Story = { args: { kind: "filters" } };

/** A list without a search: its button says Filters, and the count says there are more. */
export const NoSearch: Story = { args: { kind: "noSearch" } };

/** No rows: with filters set, NothingMatches offers Clear filters. */
export const NothingMatchesStory: Story = { args: { kind: "nothing" } };
