// The section parts of the admin extension runtime (ADR 0047, docs/spec/13-admin.md#extensions): SectionLink,
// useSectionNavigate, EntryLink and useLeaveQuestion. They live in their own file and are re-exported by
// extensions/runtime.tsx.
import { useCallback, useContext, useEffect, useRef, useState, type MouseEvent as ReactMouseEvent, type ReactNode } from "react";
import { Link, useBlocker, useNavigate, useRouter, useRouterState } from "@tanstack/react-router";
import { Tooltip, TooltipTrigger } from "react-aria-components";
import type { EntryLinkProps, LeaveQuestionTexts, SectionLinkProps, SectionNavigate } from "@aronia-cms/admin-extensions";
import { Icon as AdminIcon, type IconName } from "../../components/icons.js";
import { LeaveRequestContext, SectionNameContext, SectionPathContext } from "./context.js";
import { sectionSplat } from "./path.js";
import { searchFromText } from "./search.js";

export { sectionSplat } from "./path.js";

/** One path segment decoded, keeping it as it is when it isn't valid percent encoding. */
function decodeSegment(segment: string): string {
  try {
    return decodeURIComponent(segment);
  } catch {
    return segment;
  }
}

/** The path inside an extension's section that an address names, decoded. */
export function sectionPathOf(section: string, pathname: string): string[] {
  if (section.length === 0) return [];
  const here = pathname.replace(/^\/admin(?=\/|$)/, "");
  const prefix = `/${section}`;
  if (here !== prefix && !here.startsWith(`${prefix}/`)) return [];
  return here
    .slice(prefix.length)
    .split("/")
    .filter((part) => part.length > 0)
    .map(decodeSegment);
}

/** The path inside the section shown now: what the current tab and the page's trail go by. */
export function useSectionPath(section: string): readonly string[] {
  const inContext = useContext(SectionPathContext);
  const pathname = useRouterState({ select: (state) => state.location.pathname });
  return inContext ?? sectionPathOf(section, pathname);
}

function useSectionName(caller: string): string {
  const name = useContext(SectionNameContext);
  if (name.length === 0) throw new Error(`${caller} can only be used inside an admin section.`);
  return name;
}

/** The classes of a link that looks like a button when it has a variant. */
function lookClass(className: string | undefined, variant: SectionLinkProps["variant"], size: SectionLinkProps["size"]): string | undefined {
  if (variant === undefined) return className;
  const look = `button button-${variant}${size === "sm" ? " button-sm" : ""}`;
  return className ? `${look} ${className}` : look;
}

/** The icon and words inside a link, in Button's order. */
function LinkContent({ icon, children }: { icon: SectionLinkProps["icon"]; children?: ReactNode }): ReactNode {
  return (
    <>
      {icon !== undefined ? <AdminIcon name={icon as IconName} /> : null}
      {children}
    </>
  );
}

/** The tip around a link, as Button has it. */
function withTip(link: ReactNode, tip: string | undefined): ReactNode {
  if (tip === undefined) return link;
  return (
    <TooltipTrigger delay={400}>
      {link}
      <Tooltip className="extension-tip" placement="top">
        {tip}
      </Tooltip>
    </TooltipTrigger>
  );
}

type SectionLinkImplProps = SectionLinkProps & {
  /** Whether the router marks the link active by itself. SectionTabs marks its own current tab, so it turns this off. */
  trackActive?: boolean | undefined;
};

/** A link to a path and search inside the extension's own section. */
export function SectionLink({
  path,
  search,
  children,
  variant,
  size,
  icon,
  tip,
  className,
  "aria-label": ariaLabel,
  trackActive = true,
  ...rest
}: SectionLinkImplProps): ReactNode {
  const section = useSectionName("SectionLink");
  const navigate = useNavigate();
  const router = useRouter();
  const name = ariaLabel ?? (children === undefined ? tip : undefined);
  const options = { to: "/$section/$" as const, params: { section, _splat: sectionSplat(path) }, search: searchFromText(search) as never };
  const classes = lookClass(className, variant, size);
  const body = <LinkContent icon={icon}>{children}</LinkContent>;
  const shared = {
    ...(classes !== undefined ? { className: classes } : {}),
    ...(name !== undefined ? { "aria-label": name } : {}),
    ...rest,
  };
  if (trackActive) {
    return withTip(
      <Link {...options} activeOptions={{ exact: true, includeSearch: false }} {...shared}>
        {body}
      </Link>,
      tip,
    );
  }
  const href = router.buildLocation(options).href;
  const onClick = (event: ReactMouseEvent<HTMLAnchorElement>) => {
    if (event.defaultPrevented || event.button !== 0 || event.metaKey || event.altKey || event.ctrlKey || event.shiftKey) return;
    if (event.currentTarget.target && event.currentTarget.target !== "_self") return;
    event.preventDefault();
    void navigate(options);
  };
  return withTip(
    <a href={href} onClick={onClick} {...shared}>
      {body}
    </a>,
    tip,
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
export function EntryLink({
  id,
  locale,
  changeset,
  children,
  variant,
  size,
  icon,
  tip,
  className,
  "aria-label": ariaLabel,
  ...rest
}: EntryLinkProps): ReactNode {
  const search: Record<string, string> = {};
  if (locale !== undefined) search["locale"] = locale;
  if (changeset !== undefined) search["changeset"] = changeset;
  const name = ariaLabel ?? (children === undefined ? tip : undefined);
  const classes = lookClass(className, variant, size);
  return withTip(
    <Link
      to="/entries/$id"
      params={{ id }}
      search={search}
      {...(classes !== undefined ? { className: classes } : {})}
      {...(name !== undefined ? { "aria-label": name } : {})}
      {...rest}
    >
      <LinkContent icon={icon}>{children}</LinkContent>
    </Link>,
    tip,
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
