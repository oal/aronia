// A plain document on the stage (docs/spec/13-admin.md#documents): People, Statistics, System, the person's own settings
// and the schema plan are all this one page. A section's tabs, then the page's one heading, one width, its place as the
// bar's steps (the one way back) and its main action in the bar. What it reads looks the same everywhere while it loads,
// when it fails, when there is nothing and when it isn't for the person.
import { Link, useRouterState } from "@tanstack/react-router";
import { useContext, useEffect, useLayoutEffect, useRef, type ReactNode, type Ref } from "react";
import { describeProblem } from "../api.js";
import { useDocumentTitle, useI18n } from "../i18n/i18n.js";
import { BarSlot, ShellContext, useBreadcrumbs, type Crumb, type PagePath } from "./frame.js";
import { Icon, type IconName } from "./icons.js";
import { Loading, ProblemNotice } from "./Problem.js";
import { Button, EmptyState, Notice, PageHeader } from "./ui.js";

export interface DocumentTab {
  to: PagePath;
  label: string;
  /** What the tabs keep of the address (Statistics' period). */
  search?: Readonly<Record<string, unknown>>;
}

/** A section of documents: its tabs, for whoever has more than one, over the page (`children`, the route's outlet). */
export function DocumentSection({ label, tabs, children }: { label: string; tabs: readonly DocumentTab[]; children: ReactNode }) {
  const nav = useRef<HTMLElement>(null);
  const path = useRouterState({ select: (s) => s.location.pathname });
  // The page itself, or the one it is below: a section's first page has the address the others start with.
  const current = tabs.filter((tab) => path === tab.to || path.startsWith(`${tab.to}/`)).sort((a, b) => b.to.length - a.to.length)[0];
  // On a phone the tabs scroll sideways: the one shown is brought into view, without moving the page.
  useEffect(() => {
    const at = nav.current?.querySelector('[aria-current="page"]')?.getBoundingClientRect();
    const box = nav.current?.getBoundingClientRect();
    if (nav.current && at && box && (at.right > box.right || at.left < box.left)) nav.current.scrollLeft += at.left - box.left - (box.width - at.width) / 2;
  }, [path, tabs.length]);
  return (
    <>
      {tabs.length > 1 ? (
        <nav ref={nav} className="tabs" aria-label={label}>
          {tabs.map((tab) => (
            <Link key={tab.to} to={tab.to} search={tab.search ?? {}} className="tab" activeOptions={{ exact: true, includeSearch: false }} aria-current={tab === current ? "page" : undefined}>
              {tab.label}
            </Link>
          ))}
        </nav>
      ) : null}
      {children}
    </>
  );
}

export interface DocumentPageProps {
  title: string;
  /** The steps before the page in the bar, each a way back. */
  trail?: readonly Crumb[];
  lede?: ReactNode;
  /** What the thing is now, beside its name (a Badge). */
  mark?: ReactNode;
  /** Beside the heading: what is quieter than the main action. */
  tools?: ReactNode;
  /** The page's main action, in the bar (a BarAction). */
  action?: ReactNode;
  /** What was just done, said as it happens. */
  said?: string | null | undefined;
  /** What just went wrong. */
  problem?: unknown;
  children?: ReactNode;
}

export function DocumentPage({ title, trail = [], lede, mark, tools, action, said, problem, children }: DocumentPageProps) {
  useDocumentTitle(title);
  useBreadcrumbs([...trail, { label: title }]);
  // What is changed here is changed at once: no draft, and no switch for where edits go.
  const { setPlain } = useContext(ShellContext);
  useLayoutEffect(() => {
    setPlain(true);
    return () => setPlain(false);
  }, [setPlain]);
  const page = useRef<HTMLDivElement>(null);
  useFocusKept(page, said);
  return (
    <div ref={page} className="document">
      <div>
        <PageHeader
          title={
            mark ? (
              <>
                {title} {mark}
              </>
            ) : (
              title
            )
          }
          lede={lede}
          actions={tools}
        />
        {/* There before anything is said, so it is heard as it comes. */}
        <div role="status" data-testid="document-status">
          {said ? (
            <Notice tone="success" testId="document-said">
              <p>{said}</p>
            </Notice>
          ) : null}
        </div>
      </div>
      {problem ? <ProblemNotice error={problem} /> : null}
      {children}
      {action ? <BarSlot place="action">{action}</BarSlot> : null}
    </div>
  );
}

/** The button that was pressed may be gone once it is done (Disable): the focus goes to the heading, when the dialog has closed. */
function useFocusKept(page: { readonly current: HTMLElement | null }, said: string | null | undefined) {
  useEffect(() => {
    if (!said) return;
    let tries = 0;
    let timer: ReturnType<typeof setTimeout> | undefined;
    // Twice in a row nowhere: a closing dialog gives the focus back a moment after it is gone.
    let lost = false;
    const look = () => {
      const nowhere = document.activeElement === null || document.activeElement === document.body;
      if (nowhere && lost) {
        const heading = page.current?.querySelector<HTMLElement>("h1");
        heading?.setAttribute("tabindex", "-1");
        heading?.focus();
        return;
      }
      lost = nowhere;
      if (tries++ < 20) timer = setTimeout(look, 50);
    };
    look();
    return () => clearTimeout(timer);
  }, [page, said]);
}

export interface DocumentPartProps {
  id: string;
  title: ReactNode;
  text?: ReactNode;
  /** What the part's thing is now, beside its name (a Badge). */
  mark?: ReactNode;
  /** What can be done with this part alone, at the end of its heading's row. */
  tools?: ReactNode;
  /** Without a card around it: what it holds has one (a table). */
  bare?: boolean;
  children: ReactNode;
}

/** A part of a document in a card, under its own heading. */
export function DocumentPart({ id, title, text, mark, tools, bare = false, children }: DocumentPartProps) {
  const heading = (
    <h2 id={id} className="section-title">
      {title}
    </h2>
  );
  return (
    <section className={bare ? "document-part" : "card document-part"} aria-labelledby={id}>
      {mark || tools ? (
        <div className="document-part-head">
          {heading}
          {mark}
          {tools ? <div className="buttons">{tools}</div> : null}
        </div>
      ) : (
        heading
      )}
      {text ? <p className="section-text">{text}</p> : null}
      {children}
    </section>
  );
}

/** A page's main action in the bar; a phone's bar says `short`. `danger`: it takes something away. */
export function BarAction({ ref, icon, label, short, danger = false, onPress, isDisabled, testId }: { ref?: Ref<HTMLButtonElement>; icon?: IconName; label: string; short?: string; danger?: boolean; onPress: () => void; isDisabled?: boolean; testId?: string }) {
  const { panel } = useContext(ShellContext);
  return (
    <Button
      ref={ref}
      variant={danger ? "danger" : "primary"}
      {...(icon ? { icon } : {})}
      isDisabled={isDisabled ?? false}
      onPress={() => {
        panel.picked();
        onPress();
      }}
      data-testid={testId}
    >
      {short === undefined ? (
        label
      ) : (
        <>
          <span className="bar-long">{label}</span>
          <span className="bar-short" aria-hidden="true">
            {short}
          </span>
        </>
      )}
    </Button>
  );
}

/** What a page reads, as useQuery has it. */
export interface Reading<T> {
  data: T | undefined;
  error: unknown;
  isPending: boolean;
  isError: boolean;
  refetch: () => unknown;
}

/** What a document shows of what it reads: that it loads, that it failed and a way to try again (`missing`: that it isn't there), or `children` with it. */
export function Read<T>({ query, missing, children }: { query: Reading<T>; missing?: ReactNode; children: (data: T) => ReactNode }) {
  const i18n = useI18n();
  const { t } = i18n;
  if (query.isPending) return <Loading label={t("common.loading")} />;
  if (query.isError || query.data === undefined) {
    const problem = describeProblem(query.error, i18n);
    if (missing && problem.code === "not_found") return <>{missing}</>;
    // Asking again gives the same answer where it isn't for the person, or isn't there.
    const again = problem.code !== "refused" && problem.code !== "not_found";
    return (
      <ProblemNotice problem={problem}>
        {again ? (
          <div className="buttons">
            <Button onPress={() => void query.refetch()}>{t("common.retry")}</Button>
          </div>
        ) : null}
      </ProblemNotice>
    );
  }
  return <>{children(query.data)}</>;
}

/** Nothing to show, or nothing for this person: why, in a card. */
export function EmptyDocument({ icon, title, children }: { icon: IconName; title: string; children?: ReactNode }) {
  return (
    <div className="card" data-testid="document-empty">
      <EmptyState icon={icon} title={title}>
        {children}
      </EmptyState>
    </div>
  );
}

/** The mark of a tab's page that the person may not see (an address typed by hand). */
export function NoAccess({ title, trail, text }: { title: string; trail?: readonly Crumb[]; text: string }) {
  return (
    <DocumentPage title={title} trail={trail ?? []}>
      <EmptyDocument icon="lock" title={text} />
    </DocumentPage>
  );
}
