// The panel's Today tab (docs/spec/13-admin.md#today): what needs the person now and what they were doing, each row opening
// its thing on the stage. First what was sent back to them, then the reviews that wait for them, what they asked others to look at, what they were
// writing, and below that what goes on around them: changesets in progress, scheduled and published lately, and what the
// statistics found. A section without anything isn't drawn, and a changeset is in one of them only.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useEffect, useRef, type MouseEvent, type ReactNode } from "react";
import { mayRun, useAccess, useAdminClient, useAnyPreview, useApp, useIsMe, useSessionInfo, useSite, useWorkingIn } from "../../app.js";
import { nobodyCan, whoCan } from "../../components/Approvers.js";
import { ChangesetSites } from "../../components/ChangesetSites.js";
import { useStaged } from "../../components/frame.js";
import { Icon, type IconName } from "../../components/icons.js";
import { initials } from "../../components/PersonMenu.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { RelativeTime, StateBadge } from "../../components/ui.js";
import { useI18n, type I18n } from "../../i18n/i18n.js";
import { actorName, actorWithClient, authorsText, changesetTitle, type ActorLike } from "../../model/review.js";
import { siteLabelOf } from "../../model/site.js";
import { askedBy, editedIn, isWriting, mergeNewest, type Changeset, type EditorRow, type Entry, type Sorted, type Stream } from "../../model/today.js";
import { askForCaret } from "../../editor/caret.js";
import { useContentModel } from "../content/ContentLayout.js";
import { NewPage, useNewPage } from "../content/NewPage.js";
import type { FormModel } from "../../model/form.js";
import { allFailed, failedTakedown } from "../../model/endTime.js";
import { formatHere } from "../changeset/zones.js";
import { useToSharedDraft } from "../content/scope.js";
import { useFindings, WorthALook } from "../statistics/WorthALook.js";
import { useChangesets, useFailedTakedowns, useKept, useMine, useMyEntries, useRows, type Listed, type Waiting } from "./reads.js";

type Unfinished = { kind: "entry"; entry: Entry } | { kind: "changeset"; item: Changeset };
const timeOf = (row: Unfinished) => (row.kind === "entry" ? row.entry.updatedAt : row.item.updatedAt);
const keyOf = (row: Unfinished) => (row.kind === "entry" ? `e:${row.entry.id}` : `c:${row.item.id}`);

/** `shown`: whether the tab can be seen; it reads nothing while it can't. `waiting` is the panel's, whose tab has the number. */
export function Today({ shown, waiting, onPick }: { shown: boolean; waiting: Waiting; onPick: () => void }) {
  const { t } = useI18n();
  const access = useAccess();
  const { scope, ready } = useSite();
  const { model } = useContentModel();
  const anyPreview = useAnyPreview();
  const compares = anyPreview && mayRun(access.data, "preview.createToken");
  const mine = useMine(waiting, shown);
  const { sorted } = mine;
  const drafts = useMyEntries("draft", shown);
  const edits = useMyEntries("changed", shown);
  const takedowns = useFailedTakedowns(shown);
  const others = useChangesets("progress", { finished: false }, shown, 20);
  const scheduled = useChangesets("scheduled", { state: "scheduled", sort: "publishAt" }, shown);
  const published = useChangesets("published", { state: "published" }, shown);
  const findings = useFindings(shown);
  useSavedEntry(shown);

  const reviews = access.data?.approve ?? false;
  // The first sections come together: a changeset would jump from one to another as the lists arrive.
  const unread = !ready || access.data === undefined || (reviews && waiting.list.pending) || mine.owned.pending || mine.authored.pending || sorted.deciding;
  // Once drawn they stay, while a next page or a changeset that came since is read.
  const settling = useKept(!unread, true) === null;
  const progress = others.items.filter((c) => c.state !== "scheduled" && !sorted.placed.has(c.id));

  const here = (e: Entry) => isWriting(e) && e.hasDraftChanges !== false && (scope === null || e.site === null || e.site === scope);
  const entries = (list: Listed<Entry>): Stream<Unfinished> => ({
    items: list.items.filter(here).map((entry) => ({ kind: "entry", entry })),
    downTo: list.items.at(-1)?.updatedAt ?? null,
    more: list.more,
  });
  const own = (list: Listed<Changeset>): Stream<Unfinished> => {
    const read = new Set(list.items.map((c) => c.id));
    return { items: sorted.writing.filter((c) => read.has(c.id)).map((item) => ({ kind: "changeset", item })), downTo: list.items.at(-1)?.updatedAt ?? null, more: list.more };
  };
  const lists = [drafts, edits, mine.owned, mine.authored] as const;
  const writing = mergeNewest([entries(drafts), entries(edits), own(mine.owned), own(mine.authored)], timeOf, keyOf);
  const writingList: Listed<Unfinished> = {
    items: writing.items,
    more: lists.some((l) => l.more) || (sorted.deciding && writing.items.length > 0),
    pending: drafts.pending || edits.pending,
    error: drafts.error ?? edits.error ?? mine.owned.error ?? mine.authored.error,
    fetching: lists.some((l) => l.fetching) || sorted.deciding,
    next: () => writing.behind.forEach((i) => lists[i]?.next()),
  };

  const failedHere = takedowns.items.filter((e) => scope === null || e.site === null || e.site === scope);
  const all = [writingList, takedowns, others, scheduled, published];
  const reading = settling || all.some((l) => l.pending) || findings.pending;
  const failed = all.some((l) => l.error) || Boolean(waiting.list.error ?? mine.owned.error ?? mine.authored.error);
  const nothing = !reading && !failed && waiting.items.length + failedHere.length + sorted.returned.length + sorted.withEditor.length + writing.items.length + progress.length + scheduled.items.length + published.items.length + findings.items.length === 0 && !all.some((l) => l.more);

  if (access.data === undefined && access.isError)
    return (
      <div className="today" data-testid="today">
        <ProblemNotice error={access.error} />
      </div>
    );
  if (settling)
    return (
      <div className="today" data-testid="today">
        <Loading label={t("common.loading")} />
      </div>
    );
  return (
    <div className="today" data-testid="today">
      {nothing ? <FirstDay model={model} onPick={onPick} /> : null}
      <Section id="takedowns" title={t("today.takedowns")} list={{ ...takedowns, items: failedHere }}>
        {(entry) => <TakedownRow key={entry.id} entry={entry} />}
      </Section>
      <Section id="returned" title={t("today.returnedToYou")} list={{ ...mine.owned, items: sorted.returned, more: false, error: null }} quiet>
        {(row) => <ReturnedRow key={row.item.id} row={row} />}
      </Section>
      {reviews ? (
        <Section id="waiting" title={t("today.waiting")} list={{ ...waiting.list, items: waiting.items, more: waiting.list.more || (waiting.deciding && waiting.items.length > 0), fetching: waiting.list.fetching || waiting.deciding }} count={waiting.count}>
          {(item) => <ReviewRow key={item.id} item={item} waiting={waiting} />}
        </Section>
      ) : null}
      <Section id="editor" title={t("today.editor")} list={{ ...mine.owned, items: sorted.withEditor, more: mine.owned.more || mine.authored.more || sorted.deciding, fetching: mine.owned.fetching || mine.authored.fetching || sorted.deciding, error: mine.owned.error ?? mine.authored.error, next: () => (mine.owned.next(), mine.authored.next()) }} quiet>
        {(row) => <EditorRowView key={row.item.id} row={row} />}
      </Section>
      <Section id="writing" title={t("today.writing")} list={writingList}>
        {(row) => (row.kind === "entry" ? <EntryRow key={keyOf(row)} entry={row.entry} /> : <ChangesetRow key={keyOf(row)} item={row.item} icon="changesets" says={<Whose item={row.item} />} at={row.item.updatedAt} />)}
      </Section>
      <Section id="progress" title={t("today.progress")} list={{ ...others, items: progress }}>
        {(item) => <ChangesetRow key={item.id} item={item} says={<Authors item={item} />} at={item.updatedAt} end={item.state === "open" ? null : <StateBadge state={item.state} />} />}
      </Section>
      <Section id="scheduled" title={t("today.scheduled")} list={scheduled}>
        {(item) => <ChangesetRow key={item.id} item={item} icon="clock" says={<PublishesAt at={item.publishAt} />} />}
      </Section>
      <Section id="published" title={t("today.published")} list={published}>
        {(item) => <ChangesetRow key={item.id} item={item} says={<Authors item={item} />} at={item.publishedAt ?? item.updatedAt} beside={compares ? <CompareLink item={item} /> : null} />}
      </Section>
      <WorthALook findings={findings} />
      <Link to="/changesets" search={{}} className="nav-link today-all" activeOptions={{ exact: true, includeSearch: false }} activeProps={{ "aria-current": "page" }} data-testid="today-all">
        <Icon name="changesets" />
        <span>{t("today.all")}</span>
      </Link>
    </div>
  );
}

/** Reads the person's edits again when the form on the stage saves something a row says: its status or its title. */
function useSavedEntry(shown: boolean) {
  const client = useQueryClient();
  const staged = useStaged();
  const seen = useRef<{ id: string; as: string } | null>(null);
  const id = staged?.id ?? null;
  const as = JSON.stringify([staged?.status ?? null, staged?.title ?? null]);
  useEffect(() => {
    if (id === null || !shown) return;
    const saved = seen.current?.id === id && seen.current.as !== as;
    seen.current = { id, as };
    if (saved) void client.invalidateQueries({ queryKey: ["entries", "today"] });
  }, [client, id, as, shown]);
}

/** Nothing anywhere: how to begin. */
function FirstDay({ model, onPick }: { model: FormModel | null; onPick: () => void }) {
  const { t } = useI18n();
  const { site, allSites } = useSite();
  if (model === null) return null;
  return site === null || allSites ? (
    <p className="side-panel-note" data-testid="today-nothing">
      {t("today.nothing")}
    </p>
  ) : (
    <Begin model={model} site={site} onPick={onPick} />
  );
}

function Begin({ model, site, onPick }: { model: FormModel; site: string; onPick: () => void }) {
  const { t } = useI18n();
  const mayBegin = useNewPage(model, site, onPick).open !== null;
  return (
    <div className="today-begin" data-testid="today-nothing">
      <p className="side-panel-note">{t(mayBegin ? "today.begin" : "today.nothing")}</p>
      <NewPage model={model} site={site} testId="today-new-page" onPick={onPick} />
    </div>
  );
}

/** A section's rows, a few at first. Nothing while it has none; `quiet` leaves a problem to the section that shares its list. */
function Section<T>({ id, title, list, count, quiet = false, children }: { id: string; title: string; list: Listed<T>; count?: string | null; quiet?: boolean; children: (item: T) => ReactNode }) {
  const { t } = useI18n();
  const { shown, showMore, hasMore } = useRows(list.items.length, list.more, list.fetching, list.error !== null && list.error !== undefined, list.next);
  const failed = Boolean(list.error) && !quiet;
  // Show more goes with the last page: the first row it brought takes the focus it had.
  const rows = useRef<HTMLUListElement>(null);
  const asked = useRef<number | null>(null);
  useEffect(() => {
    if (hasMore || asked.current === null) return;
    const from = asked.current;
    asked.current = null;
    if (document.activeElement === null || document.activeElement === document.body) rows.current?.children[from]?.querySelector("a")?.focus();
  }, [hasMore]);
  if (list.items.length === 0 && !failed && (!list.more || quiet)) return null;
  return (
    <section className="today-section" aria-labelledby={`today-${id}`} data-testid={`today-section-${id}`}>
      <h2 id={`today-${id}`} className="also-heading">
        {title}
        {count ? <span className="today-count">{count}</span> : null}
      </h2>
      {list.items.length > 0 ? <ul ref={rows} className="today-rows">{list.items.slice(0, shown).map(children)}</ul> : null}
      {failed ? <ProblemNotice error={list.error} /> : null}
      {hasMore ? (
        <button type="button" className="today-more" aria-disabled={list.fetching || undefined}
          onClick={() => {
            if (list.fetching) return;
            asked.current = Math.min(shown, list.items.length);
            showMore();
          }}
          aria-label={t("today.moreOf", { section: title })}>
          {t("changesets.more")}
        </button>
      ) : null}
    </section>
  );
}

/** Who or what a row is about: a person's initials, an agent's mark, or a sign for the kind of thing. */
function Face({ who, icon }: { who?: ActorLike | undefined; icon?: IconName | undefined }) {
  const { t } = useI18n();
  const sign = icon ?? (who && (who.client || who.kind === "service") ? "spark" : who?.kind === "system" ? "system" : null);
  return (
    <span className="today-face" data-agent={sign === "spark" ? "" : undefined} aria-hidden="true">
      {sign ? <Icon name={sign} /> : who ? initials(actorName(who, { t })) : null}
    </span>
  );
}

/** A row's words: its title, and the line under it that says who, what and when. */
function RowText({ title, children, quote }: { title: string; children: ReactNode; quote?: ReactNode }) {
  return (
    <span className="today-text">
      <span className="today-title">{title}</span>
      <span className="today-line">{children}</span>
      {quote ? <span className="today-quote">{quote}</span> : null}
    </span>
  );
}

function ChangesetRow({ item, icon, says, at, quote, end, beside }: { item: Changeset; icon?: IconName; says: ReactNode; at?: string; quote?: ReactNode; end?: ReactNode; beside?: ReactNode }) {
  const i18n = useI18n();
  // Whoever wrote last isn't known here: an agent's changeset shows its agent, anyone else's its owner.
  const who: ActorLike = item.kind === "agent" ? { ...item.owner, client: item.owner.client ?? i18n.t("people.someAgent") } : { ...item.owner, client: null };
  return (
    <li className="today-row">
      <Link to="/changesets/$id" params={{ id: item.id }} search={{}} className="today-link" activeProps={{ "aria-current": "page" }}>
        <Face who={who} icon={icon} />
        <RowText title={changesetTitle(item, i18n)} quote={quote}>
          <span>{says}</span>
          {at ? <RelativeTime value={at} /> : null}
          <ChangesetSites sites={item.sites} />
        </RowText>
        {end ? <span className="today-end">{end}</span> : null}
      </Link>
      {beside}
    </li>
  );
}

function Authors({ item }: { item: Changeset }) {
  return <>{authorsText(item, useI18n(), useAdminClient())}</>;
}

/** The person's own changeset, or whose it is where they only wrote to it. */
function Whose({ item }: { item: Changeset }) {
  const { t } = useI18n();
  const person = useSessionInfo()?.user.id ?? null;
  return <>{item.owner.id === person ? t("today.changeset") : t("today.changesetOf", { who: actorName(item.owner, { t }) })}</>;
}

function PublishesAt({ at }: { at: string | null }) {
  const { t, dateTime, relative } = useI18n();
  if (at === null) return null;
  return (
    <time dateTime={at} title={relative(at)}>
      {t("today.publishes", { when: dateTime(at) })}
    </time>
  );
}

function ReviewRow({ item, waiting }: { item: Changeset; waiting: Waiting }) {
  const { t } = useI18n();
  const adminClient = useAdminClient();
  const found = waiting.detailOf(item.id);
  const detail = found === "unknown" ? undefined : found;
  const by = detail?.requested?.by;
  return (
    <ChangesetRow
      item={item}
      says={by ? t("today.askedBy", { who: actorWithClient(by, { t }, adminClient) }) : <Authors item={item} />}
      at={item.reviewRequestedAt ?? item.updatedAt}
      end={
        detail && detail.entries > 0 ? (
          <>
            <span aria-hidden="true">{detail.entries}</span>
            <span className="visually-hidden">{t("today.entries", { count: detail.entries })}</span>
          </>
        ) : null
      }
    />
  );
}

/** The work an editor sent back, with what they said: it opens where the person goes on writing. */
function ReturnedRow({ row: { item, detail } }: { row: Sorted["returned"][number] }) {
  const i18n = useI18n();
  const adminClient = useAdminClient();
  const { by, at, comment } = detail.returned;
  const says = i18n.t("today.returned", { who: actorWithClient(by, i18n, adminClient) });
  const { first } = detail;
  if (first === null) return <ChangesetRow item={item} icon="review" says={says} at={at} quote={comment} />;
  const pick = (event: MouseEvent) => {
    if (!(event.metaKey || event.ctrlKey || event.shiftKey || event.altKey)) askForCaret(first.id, "end");
  };
  return (
    <li className="today-row">
      <Link
        to="/entries/$id"
        params={{ id: first.id }}
        search={{ ...(first.locale ? { locale: first.locale } : {}), changeset: item.id, mode: "edit" }}
        className="today-link"
        activeOptions={{ includeSearch: false }}
        activeProps={{ "aria-current": "page" }}
        onClick={pick}
        data-testid="today-returned"
      >
        <Face icon="pencil" />
        <RowText title={changesetTitle(item, i18n)} quote={comment}>
          <span>{says}</span>
          <RelativeTime value={at} />
          <ChangesetSites sites={item.sites} />
        </RowText>
      </Link>
    </li>
  );
}

/** Who the person's request waits for, by name where the core gives one. */
function waitsFor({ approvers }: NonNullable<EditorRow["detail"]>, i18n: I18n): string {
  const who = approvers && whoCan({ ...approvers, you: false }, i18n);
  return who ? i18n.t("approvers.waitsFor", { who }) : i18n.t(approvers && nobodyCan(approvers) ? "approvers.waitsForNobody" : "today.youAsked");
}

function EditorRowView({ row: { item, as, detail } }: { row: EditorRow }) {
  const i18n = useI18n();
  const { t } = i18n;
  const isMe = useIsMe();
  const adminClient = useAdminClient();
  if (as === "approved") return <ChangesetRow item={item} icon="check" says={t("today.approved")} at={item.updatedAt} />;
  const by = detail?.requested?.by;
  return (
    <ChangesetRow
      item={item}
      icon="review"
      says={!detail || !by ? t("state.in_review") : askedBy(detail, isMe) ? waitsFor(detail, i18n) : t("today.askedBy", { who: actorWithClient(by, { t }, adminClient) })}
      at={item.reviewRequestedAt ?? item.updatedAt}
    />
  );
}

/** An entry the person edits in the shared draft, opened there: from a changeset the tab leaves it, and the row says so. */
function EntryRow({ entry }: { entry: Entry }) {
  const { t, lang } = useI18n();
  const { changeset } = useWorkingIn();
  const toSharedDraft = useToSharedDraft();
  const { sites, scope } = useSite();
  const { locale, status } = editedIn(entry);
  const pick = (event: MouseEvent) => {
    if (event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    askForCaret(entry.id, "end");
    if (changeset !== null) toSharedDraft();
  };
  const where = sites.length > 1 && (scope === null || entry.site === null) ? (entry.site === null ? t("site.shared") : siteLabelOf(sites, entry.site, lang)) : null;
  return (
    <li className="today-row">
      <Link to="/entries/$id" params={{ id: entry.id }} search={{ ...(locale ? { locale } : {}), mode: "edit" }} className="today-link" activeOptions={{ includeSearch: false }} activeProps={{ "aria-current": "page" }} onClick={pick}>
        <Face icon="pencil" />
        <RowText title={entry.title ?? t("entry.untitled")}>
          <span>{t(status === "unpublished" ? "today.notPublished" : "today.unpublishedEdits")}</span>
          <RelativeTime value={entry.lastEdit?.at ?? entry.updatedAt} />
          {where ? <span>{where}</span> : null}
          {changeset !== null ? <span>{t("today.leaves")}</span> : null}
        </RowText>
      </Link>
    </li>
  );
}

/** A page that should be off the site by now: it opens where the note over the bar says why and what to do. */
function TakedownRow({ entry }: { entry: Entry }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { changeset } = useWorkingIn();
  const toSharedDraft = useToSharedDraft();
  const pick = (event: MouseEvent) => {
    if (!(event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) && changeset !== null) toSharedDraft();
  };
  // A list has the entry in one language: where the one that failed is another, each is asked.
  const others = entry.publishUntilFailed ? [] : entry.locales.filter((l) => l !== entry.locale);
  const { api } = useApp();
  const elsewhere = useQuery({
    queryKey: ["entries", "today", "takedown-in", entry.id, others.join(), entry.updatedAt],
    enabled: others.length > 0,
    queryFn: async () => {
      const reads = await Promise.all(others.map((locale) => api.call("entries.get", { entry: entry.id, locale }).then(({ sys }) => ({ ...sys, locale }), () => null)));
      return allFailed(reads.flatMap((read) => (read === null ? [] : [read])))[0] ?? null;
    },
  }).data;
  const failed = entry.publishUntilFailed ? { locale: entry.locale, at: entry.publishUntil ?? null, problem: entry.publishUntilFailed } : (elsewhere ?? null);
  const refused = failedTakedown(failed?.problem);
  const reason = refused?.kind === "entries" ? (`today.stillLive.${refused.blockers[0]!.how}` as const) : refused?.kind === "breaks" ? ("today.stillLive.breaks" as const) : null;
  const locale = failed?.locale ?? entry.locale;
  const name = entry.title ?? t("entry.untitled");
  return (
    <li className="today-row">
      <Link to="/entries/$id" params={{ id: entry.id }} search={locale ? { locale } : {}} className="today-link" activeOptions={{ includeSearch: false }} activeProps={{ "aria-current": "page" }} onClick={pick} data-testid="today-takedown">
        <Face icon="alert" />
        <RowText title={elsewhere?.locale ? t("sent.titleIn", { title: name, language: i18n.languageName(elsewhere.locale, true) }) : name}>
          <span>{failed?.at ? t("today.stillLive.at", { when: formatHere(failed.at, i18n.lang) }) : t("today.stillLive")}</span>
          {reason === null ? null : <span>{t(reason)}</span>}
          <span>{t("today.stillLive.again")}</span>
        </RowText>
      </Link>
    </li>
  );
}

function CompareLink({ item }: { item: Changeset }) {
  const i18n = useI18n();
  const label = i18n.t("today.compare", { title: changesetTitle(item, i18n) });
  return (
    <Link to="/changesets/$id/compare" params={{ id: item.id }} search={{}} className="icon-button today-compare" aria-label={label} title={i18n.t("compare.short")} data-testid="today-compare">
      <Icon name="swap" />
    </Link>
  );
}
