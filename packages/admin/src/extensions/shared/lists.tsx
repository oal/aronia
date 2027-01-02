// A list page of an admin extension (ADR 0047, docs/spec/13-admin.md#extensions): DocumentPage with the list's
// filters in the panel, its search first, and the main filter drawn as PanelChoice.
import { createContext, useContext, useLayoutEffect, type ReactNode } from "react";
import type { FilterChoiceProps, ListPageProps, NothingMatchesProps } from "@aronia-cms/admin-extensions";
import { ListFiltersButton, ListPanel, NothingMatches as AdminNothingMatches, PanelChoice, PanelSearch } from "../../components/ListPanel.js";
import type { IconName } from "../../components/icons.js";
import { useListCount } from "../../pages/content/EntryList.js";
import { useSectionName } from "../sections/context.js";
import { useSectionPath } from "../sections/runtime.js";
import { DocumentPage, EmptyDocument, InCardContext } from "./components.js";

/** What a ListPage gives its children: how many filters are set (the search included), and how to clear them. */
interface ListPageContextValue {
  active: number;
  onClear: () => void;
}

const ListPageContext = createContext<ListPageContextValue | null>(null);

/** How many ListPages are mounted. Only one at a time may be. */
let mounted = 0;

/** A DocumentPage with its filters in the panel. One at a time. Only in a section. */
export function ListPage({ filters, tools, title, children, ...rest }: ListPageProps): ReactNode {
  const section = useSectionName("ListPage");
  const path = useSectionPath(section);
  const count = useListCount();
  const search = filters.search;
  const active = filters.active + (search !== undefined && search.value !== "" ? 1 : 0);
  useLayoutEffect(() => {
    mounted += 1;
    if (mounted > 1) console.error("ListPage: only one ListPage can be mounted at a time.");
    return () => {
      mounted -= 1;
    };
  }, []);
  const countText = filters.count === null || filters.count === undefined ? null : count(filters.count.shown, filters.count.more === true);
  return (
    <DocumentPage
      {...rest}
      title={title}
      tools={
        <>
          {tools}
          <ListFiltersButton active={active} search={search !== undefined} />
        </>
      }
    >
      <ListPanel
        key={JSON.stringify(path)}
        name={title}
        active={active}
        onClear={filters.onClear}
        count={countText}
      >
        {search !== undefined ? (
          <PanelSearch label={search.label} value={search.value} onChange={search.onChange} {...(search.testId !== undefined ? { testId: search.testId } : {})} />
        ) : null}
        {filters.children}
      </ListPanel>
      <ListPageContext.Provider value={{ active, onClear: filters.onClear }}>
        {children}
      </ListPageContext.Provider>
    </DocumentPage>
  );
}

/** A list's main filter: every choice in sight, with its `count` where that is known. */
export function FilterChoice<T extends string = string>({ label, value, options, onChange }: FilterChoiceProps<T>): ReactNode {
  return <PanelChoice<T> label={label} value={value} options={options} onChange={onChange} />;
}

/** In the place of an empty list. With filters set it has Clear filters. Only in a ListPage. */
export function NothingMatches({ icon, title }: NothingMatchesProps): ReactNode {
  const list = useContext(ListPageContext);
  if (list === null) throw new Error("NothingMatches can only be used inside a ListPage.");
  const inCard = useContext(InCardContext);
  if (list.active === 0) return <EmptyDocument icon={icon} title={title} />;
  const empty = <AdminNothingMatches icon={icon as IconName} title={title} onClear={list.onClear} />;
  return inCard ? empty : <div className="card">{empty}</div>;
}
