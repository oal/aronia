// Publishing from the entry editor (docs/spec/13-admin.md#publishing), for entries in the shared draft. The dialog is
// about the entry it was opened from, which is ticked; the person's other unpublished edits and those of others are
// listed under it, unticked. Each ticked entry's own dry run (entries.publish) says what it publishes, or its problems,
// and an entry with a problem comes unticked without holding the others back. One whose only problem is that an entry it needs
// isn't live goes along when that entry is ticked too. Right before anything moves, what is typed is saved and the dry runs
// are asked again: it stops when one isn't what was shown. One entry publishes with entries.publish and
// its dry run's confirm token. Several go live together through a changeset made for them (`SharedMove`), which is also
// how what is ticked is scheduled or sent for approval. In a changeset, the editor's publish is the changeset's
// (PublishChangesetDialog). Nothing here decides what may publish: a dry run's answer does.
import { useQueryClient } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useEffect, useId, useMemo, useRef, useState, type KeyboardEvent, type MouseEvent, type ReactNode } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import { dryRunOutdated } from "../api.js";
import { mayRun, throughAgent, useAccess, useAdminClient, useApp, useSite, type Access } from "../app.js";
import { builtInLabel } from "../components/fieldLabels.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { refreshAfterChange } from "../components/refresh.js";
import { Button, CheckboxField, Notice, RelativeTime, TextAreaField, TextInputField } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { fieldLabel, typeLabel, type FormModel, type TypeDef } from "../model/form.js";
import { actorWithClient } from "../model/review.js";
import { writes, type Rights } from "../model/rights.js";
import { asNoun } from "../pages/content/parts.js";
import { PublishProblems, useEntryTitles } from "../pages/changeset/PublishProblems.js";
import { LapseNotice, ScheduleFields, useScheduleTime } from "../pages/changeset/ScheduleFields.js";
import { formatInZone } from "../pages/changeset/zones.js";
import { useChecks, type Check, type PublishResult } from "./publish/checks.js";
import { useEdits, type Edit, type EditsList } from "./publish/edits.js";
import { CallKeys, mayPass, SharedMove, type Goal, type Lapse, type LeaseWarning } from "./publish/sharedMove.js";
import type { EditorSession, EditorTarget } from "./session.js";

/**
 * Whether the actor publishes an entry of a type on a site without approval, as access.mine reports it (the site and
 * type's row; for an entry outside any site, its `unsited` row; else the actor's overall answer); true while it is
 * unknown. It only names the editor's button: the dialog's dry run decides.
 */
export function publishesDirectly(access: Access | undefined, site: string | null, type: string): boolean {
  if (access === undefined) return true;
  const rows = site ? access.sites.filter((s) => s.site === site).flatMap((s) => s.types) : (access.unsited ?? []);
  const own = rows.find((ty) => ty.type === type);
  return own ? own.publishDirectly : access.publishDirectly;
}

/** What publishing an entry is from where the person works: the changeset's, the entry's own, a review request, or not theirs (null). */
export type PublishAction = "changeset" | "entry" | "request" | null;

/** Which of them the core's answers (access.mine, and the entry's rights) leave to offer. It names a button only: the dialog's dry run decides. */
export function publishActionFor(access: Access | undefined, { changeset, site, type, rights }: { changeset: string | null; site: string | null; type: string; rights: Rights }): PublishAction {
  if (changeset !== null) return mayRun(access, "changesets.publish") ? "changeset" : null;
  if (publishesDirectly(access, site, type)) return mayRun(access, "entries.publish") && rights.variant.includes("content.publish") ? "entry" : null;
  return mayRun(access, "changesets.create") && mayRun(access, "changesets.addEntry") && mayRun(access, "entries.update") && writes(rights) ? "request" : null;
}

/** The top field a change's path is in (`sections[k:7Hq2].headline` is in `sections`). */
export function topField(path: string): string {
  const at = path.search(/[.[#]/);
  return at === -1 ? path : path.slice(0, at);
}

/** What the dialog did with what was ticked, and where it is now. */
export type Released =
  /** `live`: how many of them really went live, as the core answered. */
  | { kind: "published"; entries: readonly string[]; live: number; pages: boolean }
  /** Moved into a changeset that waits for approval, or goes live at a time (in words). */
  | { kind: "asked"; entries: readonly string[]; changeset: { id: string; title: string } }
  | { kind: "scheduled"; entries: readonly string[]; changeset: { id: string; title: string }; when: string }
  /** Closed after a step failed: moved into a changeset, and neither published, scheduled nor sent (`unsure`: as far as is known). */
  | { kind: "moved"; entries: readonly string[]; changeset: { id: string; title: string }; unsure: boolean };

type View = "pick" | "ask" | "schedule" | { leased: readonly LeaseWarning[]; goal: Goal } | { lapse: Lapse; goal: Goal };

const TITLE_MAX = 200;

export function PublishEntryDialog({
  isOpen,
  onOpenChange,
  session,
  target,
  site,
  model,
  type,
  title,
  onReleased,
  onFollow,
}: {
  isOpen: boolean;
  onOpenChange: (open: boolean) => void;
  /** The open form, whose edits must be saved before publishing (a list, which has none, leaves it out). */
  session?: Pick<EditorSession, "saved">;
  target: Pick<EditorTarget, "entry">;
  /** The entry's site (null for an entry of no site): whose unpublished edits are listed. */
  site: string | null;
  model: FormModel;
  type: TypeDef;
  title: string;
  /** Told what was done, before the pages that show it are read again. */
  onReleased: (released: Released) => void | Promise<void>;
  /** A link in the dialog was followed, which closed it: where to. */
  onFollow?: (to: URL) => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess().data;
  const { sites, scope } = useSite();
  const client = useQueryClient();
  const opened = target.entry;

  const [ticked, setTicked] = useState<ReadonlySet<string>>(new Set());
  const [view, setView] = useState<View>("pick");
  const [name, setName] = useState<string | null>(null);
  const [comment, setComment] = useState("");
  const [error, setError] = useState<unknown>(null);
  const [failed, setFailed] = useState<{ goal: Goal["kind"]; entry: string | null } | null>(null);
  const [busy, setBusy] = useState<Goal["kind"] | null>(null);
  const [rechecked, setRechecked] = useState(false);
  /** The entries whose dry run wasn't what was shown, right before they would have moved. */
  const [changed, setChanged] = useState<readonly string[]>([]);
  /** Entries ticked because another needs them, which no list shows yet. */
  const [brought, setBrought] = useState<readonly string[]>([]);
  const move = useRef(new SharedMove(api));
  const keys = useRef(new CallKeys());
  const working = useRef(false);
  /** The single publish that got no answer: sent again as it was, with its key, it can't publish twice. */
  const unanswered = useRef<string | null>(null);
  const body = useRef<HTMLDivElement>(null);
  const stopped = useRef<HTMLDivElement>(null);
  const when = useScheduleTime();

  // What a dry run finds nothing for, or refuses, can't be ticked, and neither can what needs it.
  const checks = useChecks(api, access, (answers) => setTicked((now) => standing(now, (e) => answers.get(e) ?? checks.of(e))));

  const mayMove = mayRun(access, "changesets.create") && mayRun(access, "changesets.addEntry");
  const mayAsk = mayMove && mayRun(access, "changesets.requestReview");
  const lists = isOpen && mayMove && mayRun(access, "entries.find");
  // Entries of no site aren't in a site's list: on a host with one site it is left out and they are in it, else the types
  // that may have some (the core's list of them) are read beside it.
  const within = sites.length > 1 ? (site ?? scope) : null;
  const me = access?.actor.id ?? null;
  const unsited = useMemo(() => (access?.unsited ?? []).map((row) => row.type), [access]);
  const mine = useEdits(api, lists, { site: within, unsited, editedBy: "me" }, (edit) => edit.id !== opened);
  const everyone = useEdits(api, lists, { site: within, unsited, editedBy: null }, (edit) => edit.id !== opened && edit.lastEdit?.by.id !== me);
  const others: EditsList = { ...everyone, items: everyone.items.filter((edit) => !mine.items.some((own) => own.id === edit.id)) };

  const saved = async () => session === undefined || (await session.saved());
  useEffect(() => {
    if (!isOpen) return;
    move.current = new SharedMove(api);
    keys.current = new CallKeys();
    working.current = false;
    setTicked(new Set([opened]));
    setView("pick");
    setName(null);
    setComment("");
    setError(null);
    setFailed(null);
    setBusy(null);
    setRechecked(false);
    setChanged([]);
    setBrought([]);
    unanswered.current = null;
    when.start();
    checks.run(opened, saved);
    return checks.clear;
    // Checked again each time the dialog opens.
  }, [isOpen, opened]);

  // The button or box the keyboard was on may be gone or disabled after a step: it goes on from the dialog's content.
  const checkedKinds = [...ticked].map((e) => checks.of(e)?.kind).join();
  useEffect(() => {
    const at = document.activeElement;
    if (!isOpen || body.current === null) return;
    if (at === null || at === document.body || (at instanceof HTMLInputElement && at.disabled) || (at instanceof HTMLButtonElement && at.disabled && busy === null)) body.current.focus({ preventScroll: true });
  }, [isOpen, view, busy, checkedKinds]);

  // What stopped it is at the top, above a list that may be scrolled.
  useEffect(() => {
    if (error !== null || changed.length > 0) stopped.current?.scrollIntoView({ block: "center" });
  }, [error, changed]);

  // The page goes where its entry is first: read again before that, a page never published is gone from the shared draft.
  const finish = async (released: Released) => {
    onOpenChange(false);
    await onReleased(released);
    await refreshAfterChange(client, released.kind === "published" ? (move.current.changeset?.id ?? null) : released.changeset.id);
  };

  // Closed after a step failed: what the changeset is now decides what is said about it.
  const settle = async (changeset: { id: string; title: string }) => {
    const { goal, moved } = move.current;
    if (goal !== null && (await move.current.wentThrough())) await done(goal);
    else await finish({ kind: "moved", entries: [...moved], changeset, unsure: move.current.unsure });
  };

  const close = () => {
    const { changeset, moved } = move.current;
    onOpenChange(false);
    if (changeset !== null && moved.size > 0) void settle(changeset);
    else void move.current.dropIfEmpty().then((id) => (id === null ? undefined : refreshAfterChange(client, id)));
  };

  const listed = [...mine.items, ...others.items].map((e) => e.id);
  const needsOf = (entry: string): readonly string[] => {
    const check = checks.of(entry);
    return check?.kind === "waits" ? check.needs : [];
  };
  const needed = [...new Set([opened, ...listed, ...brought].flatMap(needsOf))];
  const neededTitles = useEntryTitles(isOpen ? needed : [], null);
  const known = new Map<string, { title: string; type: string }>([
    ...[...neededTitles].map(([id, e]): [string, { title: string; type: string }] => [id, { title: e.title ?? t("entry.untitled"), type: e.type }]),
    ...[...others.items, ...mine.items].map((e): [string, { title: string; type: string }] => [e.id, { title: e.title ?? t("entry.untitled"), type: e.type }]),
    [opened, { title, type: type.key }],
  ]);
  const titleOf = (entry: string) => known.get(entry)?.title ?? t("entry.untitled");
  const isPage = (entry: string) => {
    const def = model.types.get(known.get(entry)?.type ?? "") ?? (entry === opened ? type : undefined);
    return def !== undefined && (def.kind === "page" || def.hasRoute);
  };
  // In the order they are listed.
  const extra = brought.filter((e) => e !== opened && !listed.includes(e));
  const chosen = [opened, ...extra, ...listed].filter((e) => ticked.has(e));
  const count = chosen.length;
  const pages = chosen.every(isPage);
  const kinds = chosen.map((e) => checks.of(e)?.kind);
  const settled = kinds.every((kind) => kind === "ready" || kind === "approval" || kind === "waits");
  const openedCheck = checks.of(opened);
  const unsaved = openedCheck?.kind === "unsaved";
  const needsApproval = kinds.includes("approval") || (count === 0 && openedCheck?.kind === "approval");
  const maySeveral = mayMove && mayRun(access, "changesets.publish");
  const maySchedule = mayMove && mayRun(access, "changesets.schedule") && !needsApproval;
  const nothingToTick = (openedCheck?.kind === "nothing" || openedCheck?.kind === "refused") && mine.items.length + others.items.length === 0 && !mine.loading && !everyone.loading;
  const lead = chosen.includes(opened) ? opened : (chosen[0] ?? opened);
  const defaultName = (count > 1 ? t("publish.request.defaultTitleMore", { title: titleOf(lead), count: count - 1 }) : t("publish.request.defaultTitle", { title: titleOf(lead) })).slice(0, TITLE_MAX);
  const made = move.current.changeset;
  const changesetName = made?.title ?? (name ?? defaultName).trim();

  const tick = (entry: string, on: boolean) => {
    setError(null);
    setChanged([]);
    setTicked((now) => (on ? new Set([...now, entry]) : standing(new Set([...now].filter((e) => e !== entry)), checks.of)));
    const kind = checks.of(entry)?.kind;
    if (on && kind !== "ready" && kind !== "waits") checks.run(entry);
  };
  /** Ticks an entry with those it needs, which may be in no list yet. */
  const tickWith = (entry: string) => {
    const needs = needsOf(entry);
    setError(null);
    setChanged([]);
    setBrought((now) => [...now, ...needs.filter((n) => !now.includes(n))]);
    setTicked((now) => new Set([...now, entry, ...needs]));
    for (const need of needs) if (!ticked.has(need) && checks.of(need)?.kind !== "ready") checks.run(need);
  };
  const again = (entry: string) => checks.run(entry, entry === opened ? saved : undefined);

  const publishOne = async (entry: string, token: string | null) => {
    const input = { entry };
    try {
      await api.call("entries.publish", input, { idempotencyKey: keys.current.of("entries.publish", input), ...(token ? { confirmToken: token } : {}) });
    } catch (err) {
      unanswered.current = mayPass(err) ? entry : null;
      if (!dryRunOutdated(err)) throw err;
      // What the dry run showed changed meanwhile: show it again, checked anew.
      keys.current.forget("entries.publish", input);
      setRechecked(true);
      checks.run(entry);
      return;
    }
    await finish({ kind: "published", entries: [entry], live: 1, pages });
  };

  const done = async (goal: Goal) => {
    const changeset = move.current.changeset!;
    const entries = [...move.current.moved];
    const { live } = move.current;
    if (goal.kind === "publish") await finish({ kind: "published", entries, live: live.length, pages: live.every(isPage) });
    else if (goal.kind === "review") await finish({ kind: "asked", entries, changeset });
    else await finish({ kind: "scheduled", entries, changeset, when: formatInZone(goal.at, when.own, i18n.lang) });
  };

  const together = async (goal: Goal, moveAnyway: boolean) => {
    const outcome = await move.current.run(chosen, changesetName, goal, moveAnyway);
    if (outcome.kind === "leased") return setView({ leased: outcome.warnings, goal });
    if (outcome.kind === "lapse") return setView({ lapse: outcome.lapse, goal });
    await done(goal);
  };

  const release = (goal: Goal, moveAnyway = false) => {
    if (working.current || !settled || count === 0 || (goal.kind === "schedule" && Date.parse(goal.at) <= Date.now())) return;
    working.current = true;
    setBusy(goal.kind);
    setError(null);
    setFailed(null);
    setRechecked(false);
    setChanged([]);
    void (async () => {
      try {
        // Nothing goes out, or into a changeset, past text that isn't saved: the page is read again afterwards.
        if (!(await saved())) {
          checks.unsaved(opened);
          setView("pick");
          return;
        }
        const single = goal.kind === "publish" && count === 1 && move.current.changeset === null ? chosen[0]! : null;
        // What goes is what was shown: each dry run again, but for what has moved already.
        const answers = single !== null && unanswered.current === single ? null : await checks.again(chosen.filter((e) => !move.current.moved.has(e)));
        if (answers !== null && (answers.failed || answers.changed.length > 0)) {
          setChanged(answers.changed);
          setView("pick");
          return;
        }
        const only = single === null ? undefined : (answers?.of.get(single) ?? checks.of(single));
        if (single !== null && only?.kind === "ready") await publishOne(single, only.token);
        else await together(goal, moveAnyway);
      } catch (err) {
        // What was made stays, and is linked: trying again goes on from the step that failed. The page under the dialog is
        // read again once it closes.
        const step = move.current.failed;
        // Published through a changeset needs an approval that publishing each entry didn't: it is asked for there.
        if (step?.step === "publish" && isAroniaError(err) && err.reason === "approvalRequired" && mayAsk) setView("ask");
        else setView(goal.kind === "schedule" ? "schedule" : goal.kind === "review" && !needsApproval ? "ask" : "pick");
        setFailed({ goal: goal.kind, entry: step === null ? chosen[0]! : step.entry });
        setError(err);
      } finally {
        working.current = false;
        setBusy(null);
      }
    })();
  };

  const review = (): Goal => ({ kind: "review", comment: comment.trim() });
  const asking = view === "ask" || (view === "pick" && needsApproval);
  const mainDisabled =
    busy !== null || count === 0 || !settled || unsaved || (asking && (!mayAsk || changesetName.length === 0)) || (view === "pick" && !needsApproval && count > 1 && !maySeveral) || (view === "schedule" && (when.iso === null || when.passed()));
  /** The button on the right, which Ctrl/Cmd+Enter presses too. */
  const main = () => {
    if (mainDisabled) return;
    if (typeof view === "object") release("leased" in view ? view.goal : { ...view.goal, ...(view.goal.kind === "schedule" ? { despiteLapse: true } : {}) }, "leased" in view);
    else if (asking) release(review());
    else if (view === "schedule") release({ kind: "schedule", at: when.iso!, despiteLapse: false });
    else release({ kind: "publish" });
  };
  const onKey = (event: KeyboardEvent) => {
    if (event.key !== "Enter" || !(event.ctrlKey || event.metaKey) || event.nativeEvent.isComposing) return;
    // Not also what the key is on (Cancel, a tick).
    event.preventDefault();
    event.stopPropagation();
    if (!event.repeat && !nothingToTick) main();
  };

  const retry = error !== null && made !== null && failed?.goal === (asking ? "review" : view === "schedule" ? "schedule" : "publish");
  const publishLabel =
    count === 0 ? t("publish.now") : count === 1 && chosen[0] === opened ? t(pages ? "publish.do.thisPage" : "publish.do.thisEntry") : t(pages ? "publish.do.pages" : "publish.do.entries", { count });
  const mainLabel =
    busy === "publish"
      ? t("publish.publishing")
      : busy === "review"
        ? t("publish.request.sending")
        : busy === "schedule"
          ? t("publish.scheduling")
          : typeof view === "object"
            ? t("leased" in view ? (view.goal.kind === "publish" ? "publish.leased.publish" : view.goal.kind === "schedule" ? "publish.leased.schedule" : "publish.request.moveAnyway") : "publish.schedule.anyway")
            : retry
              ? t("publish.request.retry")
              : asking
                ? t("publish.request.confirm")
                : view === "schedule"
                  ? t("schedule.confirm")
                  : publishLabel;
  const heading =
    view === "schedule" || (typeof view === "object" && view.goal.kind === "schedule")
      ? count === 1
        ? t("schedule.title", { title: titleOf(lead) })
        : t(pages ? "publish.schedule.pages" : "publish.schedule.entries", { count })
      : asking || (typeof view === "object" && view.goal.kind === "review")
        ? count > 1
          ? t(pages ? "publish.request.titlePages" : "publish.request.titleEntries", { count })
          : t("publish.request.title", { title: titleOf(lead) })
        : count > 1
          ? t(pages ? "publish.do.pages" : "publish.do.entries", { count })
          : t("publish.entry.title", { title: titleOf(lead) });

  // A link followed goes under the dialog, which would hide where it leads: to a field of the open form, for one.
  const onLink = (event: MouseEvent) => {
    const link = event.target instanceof Element ? event.target.closest("a") : null;
    if (link === null || busy !== null || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    onOpenChange(false);
    if (made !== null) void refreshAfterChange(client, made.id);
    onFollow?.(new URL(link.href));
  };

  const problem =
    error === null ? null : (
      <div className="publish-stopped" ref={stopped}>
        {failed?.entry && count > 1 ? <p className="publish-failed-at">{t("publish.failedAt", { title: titleOf(failed.entry) })}</p> : null}
        {isAroniaError(error) ? (
          <PublishProblems error={error} changeset={made !== null && failed?.entry === null ? made.id : null} entry={failed?.entry ?? undefined} />
        ) : (
          <ProblemNotice error={error} />
        )}
        {made !== null ? (
          <Notice tone="info" testId="publish-request-made">
            <p>
              {i18n.rich(move.current.unsure ? "publish.madeUnsure" : madeKey(move.current.moved.size, chosen.filter((e) => !move.current.moved.has(e)).length, asking ? "review" : (failed?.goal ?? "publish")), {
                changeset: (
                  <Link to="/changesets/$id" params={{ id: made.id }} search={{}}>
                    {made.title}
                  </Link>
                ),
              })}
            </p>
          </Notice>
        ) : null}
      </div>
    );

  const askFields = (
    <>
      {made === null ? <TextInputField label={t("publish.request.name")} value={name ?? defaultName} onChange={setName} maxLength={TITLE_MAX} autoFocus={view === "ask"} /> : null}
      <TextAreaField label={t("publish.request.message")} value={comment} onChange={setComment} maxLength={2000} rows={3} />
    </>
  );
  const names = (
    <ul className="publish-names" data-testid="publish-names">
      {chosen.map((e) => (
        <li key={e}>{titleOf(e)}</li>
      ))}
    </ul>
  );

  const rowOf = (entry: string, edit: Edit | undefined): ReactNode => (
    <PublishRow
      key={entry}
      entry={entry}
      title={titleOf(entry)}
      model={model}
      type={known.get(entry)?.type ?? type.key}
      edit={edit}
      check={checks.of(entry)}
      isTicked={ticked.has(entry)}
      held={move.current.moved.has(entry)}
      isDisabled={busy !== null}
      onTick={(on) => tick(entry, on)}
      needs={needsOf(entry).map((id) => ({ id, title: titleOf(id), type: known.get(id)?.type ?? null, isTicked: ticked.has(id) }))}
      onTickWith={mayMove ? () => tickWith(entry) : null}
      onAgain={() => again(entry)}
    />
  );
  const listOf = (id: "mine" | "others", heading: string, list: EditsList, hint?: string): ReactNode =>
    list.items.length === 0 && !list.more && list.error === null && !(id === "others" && list.loading) ? null : (
      <section className="publish-group" data-testid={`publish-${id}`} aria-label={heading}>
        <h3 className="publish-group-title">{heading}</h3>
        {hint ? <p className="muted">{hint}</p> : null}
        <ul className="publish-rows">{list.items.map((edit) => rowOf(edit.id, edit))}</ul>
        {list.items.length === 0 && list.more && !list.loading && !list.error ? <p className="muted">{t("publish.others.none")}</p> : null}
        {list.error ? <ProblemNotice error={list.error} /> : null}
        {list.loading ? (
          <Loading label={t("common.loading")} />
        ) : list.more ? (
          <Button size="sm" variant="quiet" onPress={list.showMore} aria-label={t("publish.showMoreOf", { list: heading })} data-testid={`publish-${id}-more`}>
            {t("publish.showMore")}
          </Button>
        ) : null}
      </section>
    );

  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={(open) => (open ? onOpenChange(true) : close())} isDismissable={busy === null} isKeyboardDismissDisabled={busy !== null}>
      <Modal className="modal modal-wide">
        <Dialog className="dialog dialog-long" data-testid="publish-entry">
          <div className="publish-dialog" onKeyDownCapture={onKey} onClick={onLink}>
            <Heading slot="title" className="dialog-title">
              {heading}
            </Heading>
            <div className="dialog-body" ref={body} tabIndex={-1}>
              {problem}
              {view === "pick" ? (
                <>
                  {needsApproval ? (
                    <Notice tone="info" testId="publish-needs-approval">
                      <p>{t(mayAsk ? "publish.request.text" : "publish.request.cannot")}</p>
                    </Notice>
                  ) : nothingToTick ? null : (
                    <p>{t("publish.pick.text")}</p>
                  )}
                  {changed.length > 0 ? (
                    <div ref={stopped}>
                      <Notice tone="warning" role="alert" testId="publish-changed">
                        <p>{t("publish.changedSince", { list: i18n.list(changed.map((e) => titleOf(e))) })}</p>
                      </Notice>
                    </div>
                  ) : null}
                  {rechecked ? (
                    <Notice tone="info" role="status" testId="publish-rechecked">
                      <p>{t("publish.rechecked")}</p>
                    </Notice>
                  ) : null}
                  <ul className="publish-rows publish-here" data-testid="publish-here">
                    {[opened, ...extra].map((e) => rowOf(e, undefined))}
                  </ul>
                  {needsApproval && mayAsk ? askFields : null}
                  {listOf("mine", t("publish.mine"), mine)}
                  {listOf("others", t("publish.others"), others, t("publish.othersText"))}
                </>
              ) : view === "ask" ? (
                <>
                  <p>{t("publish.request.text")}</p>
                  {names}
                  {askFields}
                </>
              ) : view === "schedule" ? (
                <>
                  <p>{t("publish.schedule.text")}</p>
                  {names}
                  <ScheduleFields when={when} />
                  {when.passed() ? (
                    <Notice tone="warning" role="alert" testId="publish-schedule-passed">
                      <p>{t("publish.schedule.passed")}</p>
                    </Notice>
                  ) : null}
                </>
              ) : "leased" in view ? (
                <Notice tone="warning" role="alert" testId="publish-request-leased" title={t("publish.request.leasedTitle")}>
                  {view.leased.map((w, i) => (
                    <p key={i}>
                      {count > 1 ? <strong>{titleOf(w.entry)}: </strong> : null}
                      {w.message}
                    </p>
                  ))}
                  <p>{t("publish.request.leasedText")}</p>
                </Notice>
              ) : (
                <LapseNotice lapse={view.lapse} />
              )}
            </div>
            <div className="dialog-actions">
              {view === "pick" ? (
                <Button onPress={close} isDisabled={busy !== null}>
                  {nothingToTick ? t("common.close") : t("common.cancel")}
                </Button>
              ) : (
                <Button onPress={() => setView(typeof view === "object" && view.goal.kind === "schedule" ? "schedule" : "pick")} isDisabled={busy !== null} data-testid="publish-back">
                  {t("common.back")}
                </Button>
              )}
              {view === "pick" && !nothingToTick && maySchedule ? (
                <Button icon="clock" onPress={() => setView("schedule")} isDisabled={busy !== null || count === 0 || !settled} data-testid="publish-schedule">
                  {t("manage.schedule")}
                </Button>
              ) : null}
              {view === "pick" && !nothingToTick && mayAsk && !needsApproval ? (
                <Button icon="review" onPress={() => setView("ask")} isDisabled={busy !== null || count === 0 || !settled} data-testid="publish-ask">
                  {t("publish.request.open")}
                </Button>
              ) : null}
              {nothingToTick && view === "pick" ? null : (
                <Button
                  variant="primary"
                  icon={asking ? "review" : view === "schedule" ? "clock" : "check"}
                  onPress={main}
                  isDisabled={mainDisabled}
                  data-testid={typeof view === "object" ? "publish-request-anyway" : asking ? "publish-request-confirm" : view === "schedule" ? "publish-schedule-confirm" : "publish-confirm"}
                >
                  {mainLabel}
                </Button>
              )}
            </div>
          </div>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

/** What can stay ticked: not what has nothing to publish or a problem, nor what needs an entry that isn't ticked. */
function standing(ticked: ReadonlySet<string>, check: (entry: string) => Check | undefined): ReadonlySet<string> {
  let left = new Set(ticked);
  for (;;) {
    const next = new Set(
      [...left].filter((entry) => {
        const at = check(entry);
        return !(at?.kind === "nothing" || at?.kind === "refused" || (at?.kind === "waits" && !at.needs.every((need) => left.has(need))));
      }),
    );
    if (next.size === left.size) return next;
    left = next;
  }
}

/** Where what was ticked is, after a step failed. */
function madeKey(moved: number, waiting: number, goal: Goal["kind"]) {
  if (moved === 0) return "publish.request.made" as const;
  if (waiting > 0) return "publish.request.madeSome" as const;
  if (goal === "review") return "publish.request.madeMoved" as const;
  return goal === "schedule" ? ("publish.schedule.madeMoved" as const) : ("publish.madeMoved" as const);
}

/** One entry: its tick, whose edit it is, and once ticked what publishing it does or why it can't. */
function PublishRow({
  entry,
  title,
  model,
  type,
  edit,
  check,
  isTicked,
  held,
  isDisabled,
  onTick,
  needs,
  onTickWith,
  onAgain,
}: {
  entry: string;
  title: string;
  model: FormModel;
  type: string;
  edit: Edit | undefined;
  check: Check | undefined;
  isTicked: boolean;
  /** Moved into the changeset already: it stays ticked. */
  held: boolean;
  isDisabled: boolean;
  onTick: (on: boolean) => void;
  /** The entries that must be live for this one to be. */
  needs: readonly { id: string; title: string; type: string | null; isTicked: boolean }[];
  /** Ticks it with those (null: the person can't publish several together). */
  onTickWith: (() => void) | null;
  onAgain: () => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const about = useId();
  const together = needs.every((need) => need.isTicked);
  const stopped = check?.kind === "refused" || check?.kind === "nothing" || (check?.kind === "waits" && !together);
  const needNames = i18n.richList(
    needs.map((need) => {
      const link = (
        <Link to="/entries/$id" params={{ id: need.id }} search={{}}>
          {need.title}
        </Link>
      );
      return need.type === null ? link : i18n.rich("publish.needsNamed", { type: asNoun(typeLabel(model, need.type)), title: link });
    }),
  );
  const tryAgain = (
    <Button size="sm" onPress={onAgain} isDisabled={isDisabled} data-testid="publish-again">
      {t("publish.request.retry")}
    </Button>
  );
  // The admin itself is a client too: only another one (an agent, the CLI) is worth naming.
  const adminClient = useAdminClient();
  const last = edit?.lastEdit;
  const by = last && !throughAgent(last.by, adminClient) ? { ...last.by, client: null } : last?.by;
  return (
    <li className="publish-row" data-testid="publish-row" data-entry={entry} data-state={check?.kind}>
      <CheckboxField isSelected={isTicked} onChange={onTick} isDisabled={isDisabled || held || stopped} describedBy={about}>
        <span className="publish-row-title">{title}</span>
      </CheckboxField>
      <div id={about} className="publish-row-about">
        <p className="muted publish-row-meta">
          <span>{typeLabel(model, type)}</span>
          {edit?.status === "unpublished" ? <span>{t("publish.notLive")}</span> : null}
          {by ? (
            <span>
              {actorWithClient(by, i18n)}, <RelativeTime value={last?.at} />
            </span>
          ) : null}
        </p>
        {check?.kind === "nothing" ? <p data-testid="publish-nothing">{t("publish.entry.nothing", { title })}</p> : null}
        {check?.kind === "ready" && isTicked ? <Facts dry={check.dry} model={model} type={type} /> : null}
      </div>
      {check?.kind === "checking" && isTicked ? <Loading label={t("publish.checking")} /> : null}
      {check?.kind === "refused" ? <PublishProblems error={check.error} changeset={null} entry={entry} /> : null}
      {check?.kind === "waits" ? (
        <Notice tone={together ? "info" : "warning"} testId="publish-needs">
          <p>{i18n.rich(together ? "publish.needsWith" : "publish.needs", { list: needNames })}</p>
          {!together && onTickWith ? (
            <Button size="sm" onPress={onTickWith} isDisabled={isDisabled} data-testid="publish-tick-with">
              {t("publish.needs.tick", { count: needs.length })}
            </Button>
          ) : null}
        </Notice>
      ) : null}
      {check?.kind === "failed" ? (
        <Notice tone="warning" role="alert" testId="publish-check-failed">
          <p>{t("publish.checkFailed")}</p>
          {tryAgain}
        </Notice>
      ) : null}
      {check?.kind === "unsaved" ? (
        <Notice tone="warning" role="alert" testId="publish-unsaved">
          <p>{t("publish.unsaved")}</p>
          {tryAgain}
        </Notice>
      ) : null}
    </li>
  );
}

/** What a dry run says publishing does: the languages, the fields that change and the address. */
function Facts({ dry, model, type }: { dry: PublishResult; model: FormModel; type: string }) {
  const i18n = useI18n();
  const { t } = i18n;
  const def = model.types.get(type);
  const builtIn = builtInLabel(t);
  const fields = [...new Set(dry.changes.map((c) => topField(c.path)))].map((key) => {
    const field = def?.fields.find((f) => f.key === key);
    return field ? fieldLabel(model, { type }, field, builtIn) : key;
  });
  const parts = dry.published?.parts ?? [];
  const locales = parts.flatMap((p) => (p.locale ? [i18n.languageName(p.locale)] : []));
  const invariant = parts.some((p) => p.locale === null) && def?.localized === true;
  const routes = dry.published?.routes ?? [];
  return (
    <dl className="publish-facts" data-testid="publish-facts">
      {locales.length > 0 || invariant ? (
        <>
          <dt>{t("publish.entry.locales")}</dt>
          <dd>{i18n.list([...locales, ...(invariant ? [t("review.part.invariant")] : [])])}</dd>
        </>
      ) : null}
      <dt>{t("publish.entry.fields")}</dt>
      <dd data-testid="publish-fields">{fields.length > 0 ? i18n.list(fields) : t("publish.entry.noFields")}</dd>
      {routes.length > 0 ? (
        <>
          <dt>{t("publish.entry.address")}</dt>
          <dd className="mono">{routes.map((r) => r.path).join(", ")}</dd>
        </>
      ) : null}
    </dl>
  );
}
