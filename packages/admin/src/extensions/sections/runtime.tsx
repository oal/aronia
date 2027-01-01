// The section parts of the admin extension runtime (ADR 0047, docs/spec/13-admin.md#extensions): SectionLink,
// useSectionNavigate, EntryLink and useLeaveQuestion. They live in their own file and are re-exported by
// extensions/runtime.tsx.
import { useCallback, useContext, useEffect, useRef, useState, type ReactNode } from "react";
import { Link, useBlocker, useNavigate, useRouterState } from "@tanstack/react-router";
import type { EntryLinkProps, LeaveQuestionTexts, SectionLinkProps, SectionNavigate } from "@aronia-cms/admin-extensions";
import { LeaveRequestContext, SectionNameContext } from "./context.js";
import { searchFromText } from "./search.js";

/**
 * The path segments of a section address, as one splat: the segments are joined by `/` and the router encodes
 * them. A segment that would leave the section (`.`, `..`, a slash or a backslash) is refused.
 */
export function sectionSplat(path: readonly string[] | undefined): string {
  if (path === undefined || path.length === 0) return "";
  return path
    .map((segment) => {
      if (segment === "." || segment === ".." || segment.includes("/") || segment.includes("\\")) {
        throw new Error("A section path can't leave the extension's own section.");
      }
      return segment;
    })
    .join("/");
}

/** The path inside an extension's section that an address names, decoded. */
export function sectionPathOf(section: string, pathname: string): string[] {
  if (section.length === 0) return [];
  const here = pathname.replace(/^\/admin(?=\/|$)/, "");
  const prefix = `/${section}`;
  if (here !== prefix && !here.startsWith(`${prefix}/`)) return [];
  return here.slice(prefix.length).split("/").filter((part) => part.length > 0);
}

/** The path inside the section shown now: what the current tab and the page's trail go by. */
export function useSectionPath(section: string): string[] {
  const pathname = useRouterState({ select: (state) => state.location.pathname });
  return sectionPathOf(section, pathname);
}

function useSectionName(caller: string): string {
  const name = useContext(SectionNameContext);
  if (name.length === 0) throw new Error(`${caller} can only be used inside an admin section.`);
  return name;
}

/** A link to a path and search inside the extension's own section. */
export function SectionLink({ path, search, children, ...rest }: SectionLinkProps): ReactNode {
  const section = useSectionName("SectionLink");
  return (
    <Link to="/$section/$" params={{ section, _splat: sectionSplat(path) }} search={searchFromText(search) as never} activeOptions={{ exact: true, includeSearch: false }} {...rest}>
      {children}
    </Link>
  );
}

/** Goes to a path and search inside the extension's own section. */
export function useSectionNavigate(): SectionNavigate {
  const section = useSectionName("useSectionNavigate");
  const navigate = useNavigate();
  const [target, setTarget] = useState<{ splat: string; search: Record<string, unknown> } | null>(null);
  // The blocker reads `unsaved` from the last render. Navigating after this render lets a handler that saved (and
  // cleared its unsaved flag) go without the leave question, while a page that is still unsaved still asks.
  useEffect(() => {
    if (target === null) return;
    let live = true;
    queueMicrotask(() => {
      if (!live) return;
      setTarget((current) => (current === target ? null : current));
      void navigate({ to: "/$section/$", params: { section, _splat: target.splat }, search: target.search as never });
    });
    return () => {
      live = false;
    };
  }, [navigate, section, target]);
  return useCallback((path, search) => {
    setTarget({ splat: sectionSplat(path), search: searchFromText(search) });
  }, []);
}

/** A link to an entry's page in the admin, in the shared draft or a changeset and in a language. */
export function EntryLink({ id, locale, changeset, children, ...rest }: EntryLinkProps): ReactNode {
  const search: Record<string, string> = {};
  if (locale !== undefined) search["locale"] = locale;
  if (changeset !== undefined) search["changeset"] = changeset;
  return (
    <Link to="/entries/$id" params={{ id }} search={search} {...rest}>
      {children}
    </Link>
  );
}

/** Asks in the admin's dialog before unsaved work is left, and on closing the tab. A search change alone does not ask. */
export function useLeaveQuestion(unsaved: boolean, texts: LeaveQuestionTexts): void {
  const blocker = useBlocker({
    shouldBlockFn: ({ current, next }) => unsaved && next.pathname !== current.pathname,
    enableBeforeUnload: false,
    withResolver: true,
  });
  useEffect(() => {
    if (!unsaved) return;
    const onBeforeUnload = (event: BeforeUnloadEvent) => {
      event.preventDefault();
      event.returnValue = "";
    };
    window.addEventListener("beforeunload", onBeforeUnload);
    return () => window.removeEventListener("beforeunload", onBeforeUnload);
  }, [unsaved]);
  const { setRequest } = useContext(LeaveRequestContext);
  const latestTexts = useRef(texts);
  latestTexts.current = texts;
  const blockerRef = useRef(blocker);
  blockerRef.current = blocker;
  const status = blocker.status;
  useEffect(() => {
    if (status !== "blocked") {
      setRequest(null);
      return;
    }
    setRequest({
      texts: latestTexts.current,
      stay: () => {
        if (blockerRef.current.status === "blocked") blockerRef.current.reset?.();
      },
      leave: () => {
        if (blockerRef.current.status === "blocked") blockerRef.current.proceed?.();
      },
    });
    return () => setRequest(null);
  }, [status, setRequest]);
}
