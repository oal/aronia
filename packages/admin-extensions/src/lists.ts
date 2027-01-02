// The list part of the public admin extension API (ADR 0047, docs/spec/13-admin.md#extensions): a document page
// whose filters the admin draws in the panel.
import type { ReactNode } from "react";
import type { DocumentPageProps, EmptyDocumentProps } from "./components.js";

/** A list's filters, which the admin draws in the panel. It says how many are set wherever that shows. */
export interface ListFilters {
  /** How many filters are set. Not the search, which the admin counts, and not the sort. */
  active: number;
  /** Clears the search and every filter, in one change of address. */
  onClear: () => void;
  /** How many rows show, and whether there are more. Null or left out while it is read, or without a list. */
  count?: { shown: number; more?: boolean | undefined } | null | undefined;
  /** The list's own search, drawn first. `onChange` gets trimmed text once typing pauses, or at Enter. */
  search?: { label: string; value: string; onChange: (value: string) => void; testId?: string | undefined } | undefined;
  /** The other filters: FilterChoice, SelectField, CheckboxField. The sort goes last. */
  children?: ReactNode;
}

/** A DocumentPage with its filters in the panel. One at a time. Only in a section. */
export interface ListPageProps extends DocumentPageProps {
  filters: ListFilters;
}

/** A list's main filter: every choice in sight, with its `count` where that is known. */
export interface FilterChoiceProps<T extends string = string> {
  label: string;
  value: T;
  options: readonly { id: T; label: string; count?: number | undefined }[];
  onChange: (value: T) => void;
}

/** In the place of an empty list. With filters set it has Clear filters. Only in a ListPage. */
export type NothingMatchesProps = Pick<EmptyDocumentProps, "icon" | "title">;
