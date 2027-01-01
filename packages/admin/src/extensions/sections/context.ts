// Contexts the admin's section host gives the extension runtime: which section is shown (for SectionLink and
// useSectionNavigate) and the question before leaving unsaved work (drawn by the host in the admin's own dialog).
import { createContext } from "react";
import type { LeaveQuestionTexts, SectionNavigate } from "@aronia-cms/admin-extensions";

/** The name of the section whose page is shown, such as `opening-hours`. */
export const SectionNameContext = createContext<string>("");

/** The decoded path inside the section shown, or null outside its host. */
export const SectionPathContext = createContext<readonly string[] | null>(null);

/** Goes to a path and search inside the section shown. The section host holds the target, so the caller may unmount. */
export const SectionNavigateContext = createContext<SectionNavigate>(() => undefined);

/** A question waiting for the person: stay on the page, or leave and lose the unsaved changes. */
export interface LeaveRequest {
  texts: LeaveQuestionTexts;
  stay: () => void;
  leave: () => void;
}

export interface LeaveRequestStore {
  request: LeaveRequest | null;
  setRequest: (request: LeaveRequest | null) => void;
}

export const LeaveRequestContext = createContext<LeaveRequestStore>({ request: null, setRequest: () => undefined });
