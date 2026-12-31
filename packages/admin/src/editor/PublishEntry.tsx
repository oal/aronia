// Publishing from the entry editor (docs/spec/13-admin.md#publishing), for entries in the shared draft. The dialog is
// about the entry it was opened from, which is ticked; the person's other unpublished edits and those of others are
// listed under it, unticked. One dry run of everything ticked (entries.publish, `with` the others) says what each publishes, or
// its problems: a row with a problem says so and stops the rest until the person unticks it, and one that needs an entry which
// isn't live names it, with a way to it where there is one. Publishing sends the same call with the dry run's confirm token,
// so an edit in between is refused and shown. What is ticked is scheduled, or sent for approval, through a changeset
// made for it (`SharedMove`). In a changeset, the editor's publish is the changeset's (PublishChangesetDialog). Nothing here
// decides what may publish: the dry run's answer does.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useEffect, useId, useMemo, useRef, useState, type KeyboardEvent, type MouseEvent, type ReactNode } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import { errorText } from "../api.js";
import { mayRun, useAccess, useAdminClient, useApp, useSite, type Access } from "../app.js";
import { captureDryRun, confirmed, dryRunOutdated } from "../confirmation.js";
import { ApproversLine } from "../components/Approvers.js";
import { builtInLabel } from "../components/fieldLabels.js";
import { NotLiveNotice, WithoutTextNotice } from "../components/NotLiveList.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { refreshAfterChange } from "../components/refresh.js";
import { Button, CheckboxField, Notice, RelativeTime, TextAreaField, TextInputField } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { fieldLabel, typeLabel, type FormModel, type TypeDef } from "../model/form.js";
import { endTimes, type EndTime } from "../model/publishUntil.js";
import { actorWithClient } from "../model/review.js";
import { writes, type Rights } from "../model/rights.js";
import { siteAddress } from "../model/site.js";
import { endRefusal, refusesEnd } from "../model/endTime.js";
import { asNoun } from "../pages/content/parts.js";
import { LanguageAddedNotice, ProblemList, PublishProblems, TargetLanguageFixes, useEntryTitles, useTargetLanguageProblem, type AddedLanguage } from "../pages/changeset/PublishProblems.js";
import { LapseNotice, ScheduleFields, useScheduleTime } from "../pages/changeset/ScheduleFields.js";
import { formatInZone } from "../pages/changeset/zones.js";
import { EndRefusal, type EndAct } from "./endTime/EndRefusal.js";
import { EndTimeFields, useEndTime, type EndScope } from "./endTime/EndTimeFields.js";
import { endsText, endText } from "./endTime/words.js";
import { changedSince, revisionNow, stopped, useChecks, wentLive, type Answer, type Change, type Lack, type LanguageCheck, type Need, type Part, type Until, type Way } from "./publish/checks.js";
import { matchedWarningTexts, type MatchedWarning } from "./matchedWarnings.js";
import { useEdits, type Edit, type EditsList } from "./publish/edits.js";
import { CallKeys, mayPass, savedSince, SharedMove, type Goal, type Lapse, type LeaseWarning } from "./publish/sharedMove.js";
import type { EditorSession, EditorTarget } from "./session.js";
import { WhoEdits } from "./WhoEdits.js";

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
  | { kind: "published"; entries: readonly string[]; live: number; pages: boolean; /** When what was published comes off the site, where the person said so. */ ends?: { title: string; when: string } | null; /** Where the opened entry's page is on the site. */ page?: string | null }
  /** Moved into a changeset that waits for approval, or goes live at a time (in words). */
  | { kind: "asked"; entries: readonly string[]; changeset: { id: string; title: string } }
  | { kind: "scheduled"; entries: readonly string[]; changeset: { id: string; title: string }; when: string }
  /** Closed after a step failed: moved into a changeset, and neither published, scheduled nor sent (`unsure`: as far as is known). */
  | { kind: "moved"; entries: readonly string[]; changeset: { id: string; title: string }; unsure: boolean };

/** Whoever edits the shared draft, which is what the dialog moves. */
const SHARED_DRAFT = [null];

type View =
  | "pick"
  | "ask"
  | "schedule"
  | { leased: readonly LeaseWarning[]; notices?: readonly MatchedWarning[]; goal: Goal }
  | { noticed: readonly MatchedWarning[]; goal: Goal }
  | { lapse: Lapse; goal: Goal };

const TITLE_MAX = 200;

export function PublishEntryDialog({
  isOpen,
  onOpenChange,
  session,
  pictures = [],
  target,
  site,
  model,
  type,
  title,
  locales = [],
  end: endScope = null,
  ends = [],
  onReleased,
  onFollow,
}: {
  isOpen: boolean;
  onOpenChange: (open: boolean) => void;
  /** The open form, whose edits must be saved before publishing (a list, which has none, leaves it out). */
  session?: Pick<EditorSession, "saved">;
  /** The pictures described in the form, whose edits go along as a new picture does. */
  pictures?: readonly string[];
  target: Pick<EditorTarget, "entry">;
  /** The entry's site (null for an entry of no site): whose unpublished edits are listed. */
  site: string | null;
  model: FormModel;
  type: TypeDef;
  title: string;
  /** The entry's languages, in the site's order: a matched list's publish chooses among them. */
  locales?: readonly string[];
  /** What of the entry may be given an end time here; null where the person may give it none. */
  end?: EndScope | null;
  /** The end times it has already, in every language. */
  ends?: readonly EndTime[];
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

  /** What the person ticked themselves. Media that goes along with one of them is in the answer, and ticked with it. */
  const [picked, setPicked] = useState<ReadonlySet<string>>(new Set());
  /** The media that would go along, which they unticked. */
  const [leftOut, setLeftOut] = useState<ReadonlySet<string>>(new Set());
  const [view, setView] = useState<View>("pick");
  /** For a matched list with several languages: the languages the person has chosen (null: the ones the dry runs found ready). */
  const [localePicks, setLocalePicks] = useState<ReadonlySet<string> | null>(null);
  const [name, setName] = useState<string | null>(null);
  const [comment, setComment] = useState("");
  const [error, setError] = useState<unknown>(null);
  const [addedLanguages, setAddedLanguages] = useState<readonly AddedLanguage[]>([]);
  const [failed, setFailed] = useState<{ goal: Goal["kind"] | "publish"; entry: string | null } | null>(null);
  const [busy, setBusy] = useState<Goal["kind"] | "publish" | null>(null);
  /** Something changed since it was checked, so nothing went out: these entries did, where the answers tell. */
  const [changed, setChanged] = useState<readonly Change[] | null>(null);
  /** Entries ticked because another needs them, which no list shows yet. */
  const [brought, setBrought] = useState<readonly string[]>([]);
  const move = useRef(new SharedMove(api));
  const keys = useRef(new CallKeys());
  const working = useRef(false);
  /** Revisions read again for entries saved while others had moved already. */
  const reread = useRef(new Map<string, number | null>());
  const body = useRef<HTMLDivElement>(null);
  const notice = useRef<HTMLDivElement>(null);
  const when = useScheduleTime();
  const end = useEndTime(endScope, when);

  const saved = async () => session === undefined || (await session.saved());
  const isMedia = (key: string) => (model.types.get(key)?.assetKind ?? null) !== null;
  const checks = useChecks(api, access, saved, isMedia, { entry: opened, pictures });
  const choosesLanguages = type.localized && type.fields.some((f) => f.matched) && locales.length > 1;

  const mayMove = mayRun(access, "changesets.create") && mayRun(access, "changesets.addEntry");
  const mayAsk = mayMove && mayRun(access, "changesets.requestReview");
  const lists = isOpen && mayRun(access, "entries.find");
  // Entries of no site aren't in a site's list: on a host with one site it is left out and they are in it, else the types
  // that may have some (the core's list of them) are read beside it.
  const within = sites.length > 1 ? (site ?? scope) : null;
  const me = access?.actor.id ?? null;
  const unsited = useMemo(() => (access?.unsited ?? []).map((row) => row.type), [access]);
  const mine = useEdits(api, lists, { site: within, unsited, editedBy: "me" }, (edit) => edit.id !== opened);
  const everyone = useEdits(api, lists, { site: within, unsited, editedBy: null }, (edit) => edit.id !== opened && edit.lastEdit?.by.id !== me);
  const others: EditsList = { ...everyone, items: everyone.items.filter((edit) => !mine.items.some((own) => own.id === edit.id)) };

  useEffect(() => {
    if (!isOpen) return;
    move.current = new SharedMove(api);
    keys.current = new CallKeys();
    reread.current = new Map();
    working.current = false;
    setPicked(new Set([opened]));
    setLeftOut(new Set());
    setLocalePicks(null);
    setView("pick");
    setName(null);
    setComment("");
    setError(null);
    setFailed(null);
    setBusy(null);
    setChanged(null);
    setBrought([]);
    setAddedLanguages([]);
    when.start();
    end.start();
    asked.current = null;
    checks.ask({ entries: [opened], leftOut: new Set(), ...(choosesLanguages ? { languages: locales } : {}) });
    return checks.clear;
    // Checked again each time the dialog opens.
  }, [isOpen, opened]);

  // The button or box the keyboard was on may be gone or disabled after a step: it goes on from the dialog's content.
  useEffect(() => {
    const at = document.activeElement;
    if (!isOpen || body.current === null) return;
    if (at === null || at === document.body || (at instanceof HTMLInputElement && at.disabled) || (at instanceof HTMLButtonElement && at.disabled && busy === null && !checks.checking)) body.current.focus({ preventScroll: true });
  }, [isOpen, view, busy, checks.answer, checks.checking]);

  // What stopped it is at the top, above a list that may be scrolled.
  useEffect(() => {
    if (error !== null || changed !== null) notice.current?.scrollIntoView({ block: "center" });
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

  const edited = (changed ?? []).filter((c) => c.addresses === null);
  const movedTo = (changed ?? []).filter((c) => c.addresses !== null);

  const { answer } = checks;
  const answered = answer?.kind === "answered" ? answer : null;
  // Only the opened entry gets an end time here, and only as it goes out.
  const offersEnd = endScope !== null && picked.has(opened) && answered?.parts.get(opened)?.nothing !== true;
  const ending = offersEnd ? end.value : null;
  /** The whole entry's goes with the publish itself. */
  const until = ending?.locales === null ? ending.at : null;
  const ticked = new Set(picked);
  // Each comes after an entry that needs it.
  for (const { target, by } of answered?.brought ?? []) if (!leftOut.has(target) && by.some((entry) => ticked.has(entry))) ticked.add(target);
  const partOf = (entry: string): Part | undefined => (ticked.has(entry) ? answered?.parts.get(entry) : undefined);

  const listed = [...mine.items, ...others.items].map((e) => e.id);
  const needed = [...ticked].flatMap((e) => partOf(e)?.needs.map((need) => need.target) ?? []);
  const without = [...ticked].flatMap((e) => partOf(e)?.lacks ?? []).filter((lack) => !ticked.has(lack.target));
  const lacks = without.filter((lack) => !lack.live);
  const withoutText = (answered?.withoutText ?? []).filter((picture) => ticked.has(picture.entry));
  const along = [...(answered?.brought ?? []), ...without.filter((lack) => lack.follows).map((lack) => ({ target: lack.target, by: [lack.entry] }))].filter(({ target }) => target !== opened && !picked.has(target));
  const neededTitles = useEntryTitles(isOpen ? [...brought, ...needed, ...lacks.map((lack) => lack.target), ...withoutText.map((picture) => picture.target), ...along.map((a) => a.target)] : [], null);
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
  // Media stands under the first entry that needs it, and nowhere else.
  const under = new Map<string, string>();
  const withMedia = (entry: string): string[] => {
    const own = ticked.has(entry) ? [...new Set(along.filter(({ target, by }) => !under.has(target) && by.includes(entry)).map((a) => a.target))] : [];
    for (const target of own) under.set(target, entry);
    return [entry, ...own.flatMap(withMedia)];
  };
  const inOrder = [opened, ...extra, ...listed.filter((e) => !along.some((a) => a.target === e))].flatMap(withMedia);
  const chosen = inOrder.filter((e) => ticked.has(e));
  const clear = !checks.checking && answered !== null && answered.refused === null && chosen.every((e) => answered.parts.has(e) && !stopped(answered.parts.get(e)));
  const needsApproval = chosen.some((e) => partOf(e)?.approval === true);
  const anyUnready = choosesLanguages && answered?.languages !== undefined && locales.some((locale) => {
    const check = answered.languages?.get(locale);
    return check !== undefined && check.ready === false;
  });
  const noPickedLanguage = choosesLanguages && answered?.languages !== undefined && (answered.input.locales ?? []).length === 0;
  // What has nothing to publish stays ticked, and is no part of what goes out. The opened entry goes along while
  // it is ticked and any language has something pending (even when no language is ready to publish).
  const openedGoes = picked.has(opened) && (partOf(opened)?.nothing !== true || anyUnready === true);
  const going = chosen.filter((e) => (e === opened ? openedGoes : partOf(e)?.nothing !== true));
  const count = going.length;
  const pages = going.every(isPage);
  const canMove = count > 0;
  const maySchedule = mayMove && mayRun(access, "changesets.schedule") && !needsApproval;
  const nothingToTick = partOf(opened)?.nothing === true && count === 0 && !noPickedLanguage && mine.items.length + others.items.length === 0 && !mine.loading && !everyone.loading;
  const lead = going.includes(opened) ? opened : (going[0] ?? opened);
  const defaultName = (count > 1 ? t("publish.request.defaultTitleMore", { title: titleOf(lead), count: count - 1 }) : t("publish.request.defaultTitle", { title: titleOf(lead) })).slice(0, TITLE_MAX);
  const made = move.current.changeset;
  /** Something has moved: what is ticked is settled, and there is only going on or closing. */
  const underway = move.current.moved.size > 0;
  const changesetName = made?.title ?? (name ?? defaultName).trim();

  /** What is asked about: the opened entry comes first when ticked; with an end time that too. */
  const about = (entries: ReadonlySet<string>, without: ReadonlySet<string>) => ({
    entries: entries.has(opened) ? [opened, ...[...entries].filter((e) => e !== opened)] : [...entries],
    leftOut: without,
    until: entries.has(opened) ? until : null,
  });
  const asksLanguages = (entries: ReadonlySet<string>) => choosesLanguages && entries.has(opened);
  const withLanguages = (asked: ReturnType<typeof about>, entries: ReadonlySet<string>, picks: ReadonlySet<string> | null = localePicks) =>
    asksLanguages(entries) ? { ...asked, languages: locales, ...(picks !== null ? { locales: [...picks] } : {}) } : asked;
  const question = withLanguages(about(picked, leftOut), picked);
  const rememberAdded = (info: AddedLanguage) => setAddedLanguages((now) => (now.some((a) => a.target === info.target && a.locale === info.locale) ? now : [...now, info]));
  /** A missing language was added from this dialog: keep its notice, clear an error, and ask the dry run again. */
  const onLanguageAdded = (info: AddedLanguage) => {
    rememberAdded(info);
    setError(null);
    setFailed(null);
    setChanged(null);
    // What has moved into a changeset isn't in the shared draft to ask about: going on asks the core.
    if (move.current.moved.size === 0) checks.askAnew(question);
  };
  // Another end time is another question.
  const asked = useRef<string | null>(null);
  useEffect(() => {
    if (!isOpen || asked.current === until) return;
    asked.current = until;
    setError(null);
    setFailed(null);
    if (move.current.moved.size === 0) checks.ask(question);
  }, [isOpen, until]);
  // For some of its languages it is set in a changeset, which would refuse it after everything had moved: asked before.
  const some = ending !== null && ending.locales !== null ? { entry: opened, with: going.filter((e) => e !== opened), locales: [...ending.locales], publishUntil: ending.at } : null;
  const someCheck = useQuery({
    queryKey: ["entries", "end-check", some],
    enabled: isOpen && some !== null && clear && !underway,
    retry: false,
    gcTime: 0,
    queryFn: async () => {
      try {
        await captureDryRun((options) => api.call("entries.publish", some!, options));
      } catch (err) {
        if (refusesEnd(err, true)) return { refused: err };
      }
      return { refused: null };
    },
  });
  const endRefused = answered?.refused && refusesEnd(answered.refused, until !== null) ? answered.refused : some !== null ? (someCheck.data?.refused ?? null) : null;
  const endBlocks = (offersEnd && end.problem(view === "schedule" ? when.iso : null) !== null) || endRefused !== null || (some !== null && someCheck.isFetching);
  /** What was refused, in the words of what the person did: the opened entry's end time is the only one chosen here. */
  const endAct = (error: unknown): EndAct => {
    const refused = endRefusal(error);
    if (refused?.kind === "entries" && refused.own !== null && refused.own !== opened) return "other";
    return !offersEnd ? "other" : end.on ? "set" : ends.length > 0 ? "kept" : "without";
  };
  /** Every language's end time as it is once this is out: those it has, and what is chosen here in their place. */
  const endsAfter = (until: Until | null): EndTime[] => {
    const whole = until?.publishUntilEntry ?? ends.find((e) => e.locale === null)?.at ?? null;
    const own = new Map(ends.flatMap((e) => (e.locale === null ? [] : [[e.locale, e.at] as const])));
    if (until?.locale && until.publishUntilLocale) own.set(until.locale, until.publishUntilLocale);
    for (const locale of ending?.locales ?? []) own.set(locale, ending!.at);
    return [...[...own].flatMap(([locale, at]) => endTimes({ publishUntilEntry: whole, publishUntilLocale: at }, locale).filter((e) => e.locale !== null)), ...(whole === null ? [] : [{ locale: null, at: whole }])].sort((a, b) => Date.parse(a.at) - Date.parse(b.at));
  };
  const choose = (entries: ReadonlySet<string>, without: ReadonlySet<string> = leftOut, picks: ReadonlySet<string> | null = localePicks) => {
    setError(null);
    setFailed(null);
    setChanged(null);
    setPicked(entries);
    setLeftOut(without);
    setLocalePicks(picks);
    checks.ask(withLanguages(about(entries, without), entries, picks));
  };
  const chooseLanguage = (locale: string, on: boolean) => {
    if (answered === null) return;
    const now = new Set(localePicks ?? answered.input.locales ?? []);
    if (on) now.add(locale);
    else now.delete(locale);
    choose(picked, leftOut, now);
  };
  const chosenLanguages = localePicks ?? new Set(answered?.input.locales ?? []);
  const tick = (entry: string, on: boolean) => {
    const others = [...leftOut].filter((e) => e !== entry);
    // Unticked once, it is never ticked for the person again.
    if (!on) choose(new Set([...picked].filter((e) => e !== entry)), new Set([...others, entry]));
    else choose(under.has(entry) ? picked : new Set([...picked, entry]), new Set(others));
  };
  /** Ticks the entries one needs, which may be in no list yet. */
  const bring = (entries: readonly string[]) => {
    setBrought((now) => [...now, ...entries.filter((e) => !now.includes(e))]);
    choose(new Set([...picked, ...entries]));
  };

  /** Shows what everything ticked is now, and which of them aren't what was shown before. */
  const recheck = async (before: Answer & { kind: "answered" }, edited: string | null = null): Promise<Answer> => {
    const now = await checks.again(question);
    const changes = changedSince(before, now);
    setChanged(edited === null || changes.some((c) => c.entry === edited) ? changes : [{ entry: edited, addresses: null }, ...changes]);
    setView("pick");
    return now;
  };

  const saysEnd = (live: readonly string[]) => (ending === null || !live.includes(opened) ? null : { title, when: endsText((ending.locales ?? [null]).map((locale) => ({ locale, at: ending.at })), i18n) });
  const publish = async (shown: Answer & { kind: "answered" }) => {
    const { input, token } = shown;
    try {
      // The same call has the same key, so one that got no answer can be sent again without publishing twice.
      const result = await api.call("entries.publish", input, confirmed(token, { idempotencyKey: keys.current.of("entries.publish", input) }));
      const live = wentLive(result, input.entry);
      const at = result.published?.routes ?? [];
      const own = at.find((r) => r.locale === result.entry.locale) ?? at[0];
      await finish({ kind: "published", entries: live, live: live.length, pages: live.every(isPage), ends: saysEnd(live), page: own ? siteAddress(sites, own) : null });
    } catch (err) {
      if (mayPass(err)) throw err;
      keys.current.forget("entries.publish", input);
      const now = await recheck(shown);
      // Refused for something the dry run doesn't say: the refusal is all there is to show.
      if (!dryRunOutdated(err) && now.kind === "answered" && now.token !== null) {
        setChanged(null);
        throw err;
      }
    }
  };

  const done = async (goal: Goal) => {
    const changeset = move.current.changeset!;
    const entries = [...move.current.moved];
    if (goal.kind === "review") await finish({ kind: "asked", entries, changeset });
    else if (goal.kind === "publish") {
      const at = answered?.parts.get(opened)?.publishes?.published.routes[0];
      await finish({ kind: "published", entries, live: entries.length, pages: entries.every(isPage), ends: saysEnd(entries), page: at ? siteAddress(sites, at) : null });
    }
    else await finish({ kind: "scheduled", entries, changeset, when: formatInZone(goal.at, when.own, i18n.lang) });
  };

  const together = async (shown: Answer & { kind: "answered" }, goal: Goal, moveAnyway: boolean) => {
    // A move into a changeset names the revision that was checked, which says nothing of where the page is: that is asked again.
    if (move.current.moved.size === 0) {
      const now = await checks.again(question);
      const changes = changedSince(shown, now);
      if (now.kind !== "answered" || now.refused !== null || changes.length > 0) {
        if (now.kind === "answered") setChanged(changes);
        return setView("pick");
      }
    }
    const entries = going.map((entry) => ({ entry, revision: reread.current.get(entry) ?? shown.revisions.get(entry) ?? null }));
    try {
      const outcome = await move.current.run(entries, changesetName, goal, moveAnyway, ending === null ? null : { entry: opened, ...ending });
      if (outcome.kind === "leased") return setView({ leased: outcome.warnings, ...(outcome.notices ? { notices: outcome.notices } : {}), goal });
      if (outcome.kind === "noticed") return setView({ noticed: outcome.warnings, goal });
      if (outcome.kind === "lapse") return setView({ lapse: outcome.lapse, goal });
    } catch (err) {
      const at = move.current.failed?.entry ?? null;
      if (!savedSince(err) || at === null) throw err;
      if (move.current.moved.size === 0) return void (await recheck(shown, at));
      // The others are in the changeset already: this one goes when the person says so again.
      reread.current.set(at, await revisionNow(api, at));
      throw err;
    }
    await done(goal);
  };

  const run = (what: Goal["kind"] | "publish", work: (shown: Answer & { kind: "answered" }) => Promise<unknown>) => {
    if (working.current || answered === null) return;
    working.current = true;
    setBusy(what);
    setError(null);
    setFailed(null);
    setChanged(null);
    void (async () => {
      try {
        // Nothing goes out, or into a changeset, past text that isn't saved: the page is read again afterwards.
        if (!(await saved())) {
          checks.unsaved();
          if (!underway) setView("pick");
          return;
        }
        await work(answered);
      } catch (err) {
        // What was made stays, and is linked: trying again goes on from the step that failed. The page under the dialog is
        // read again once it closes.
        const step = move.current.failed;
        const moving = move.current.moved.size > 0;
        if ((step?.step === "schedule" || step?.step === "publish") && isAroniaError(err) && err.reason === "approvalRequired" && mayAsk) setView("ask");
        else if (what === "publish") setView("pick");
        else if (what === "schedule") setView("schedule");
        else setView(needsApproval && !moving ? "pick" : "ask");
        setFailed({ goal: what, entry: what === "publish" ? null : (step?.entry ?? null) });
        setError(err);
      } finally {
        working.current = false;
        setBusy(null);
      }
    })();
  };
  const release = (goal: Goal, moveAnyway = false) => {
    if (goal.kind === "schedule" && Date.parse(goal.at) <= Date.now()) return;
    run(goal.kind, (shown) => together(shown, goal, moveAnyway));
  };

  const review = (): Goal => ({ kind: "review", comment: comment.trim() });
  const asking = view === "ask" || (view === "pick" && needsApproval);
  const noLanguageChosen = choosesLanguages && answered?.languages !== undefined && view === "pick" && !needsApproval && (answered.input.locales ?? []).length === 0;
  const languagesNoteId = "publish-languages-note";
  // Who could approve what is ticked, before a changeset has it.
  const sending = [...going].sort();
  const approvers = useQuery({
    queryKey: ["entries", "approvers", sending],
    queryFn: () => api.call("entries.approvers", { entries: sending }),
    enabled: isOpen && asking && mayAsk && !underway && sending.length > 0 && mayRun(access, "entries.approvers"),
    retry: false,
  });
  const whoCanApprove = mayAsk ? <ApproversLine approvers={approvers.isError ? null : approvers.data?.approvers} /> : null;
  const mainDisabled =
    busy !== null || !canMove || !clear || noLanguageChosen || endBlocks || (asking && (!mayAsk || changesetName.length === 0)) || (view === "schedule" && (when.iso === null || when.passed()));
  /** The button on the right, which Ctrl/Cmd+Enter presses too. */
  const main = () => {
    if (mainDisabled) return;
    if (typeof view === "object") {
      const goal = "leased" in view || "noticed" in view ? view.goal : { ...view.goal, ...(view.goal.kind === "schedule" ? { despiteLapse: true } : {}) };
      release(goal, "leased" in view || "noticed" in view);
    } else if (asking) release(review());
    else if (view === "schedule") release({ kind: "schedule", at: when.iso!, despiteLapse: false });
    else if (some !== null || underway) release({ kind: "publish" });
    else run("publish", publish);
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
    count === 0 ? t("publish.now") : count === 1 && going[0] === opened ? t(pages ? "publish.do.thisPage" : "publish.do.thisEntry") : t(pages ? "publish.do.pages" : "publish.do.entries", { count });
  const mainLabel =
    busy === "publish"
      ? t("publish.publishing")
      : busy === "review"
        ? t("publish.request.sending")
        : busy === "schedule"
          ? t("publish.scheduling")
          : typeof view === "object"
            ? "leased" in view || "noticed" in view
              ? t(view.goal.kind === "schedule" ? "publish.leased.schedule" : view.goal.kind === "publish" ? "publish.leased.publish" : "publish.request.moveAnyway")
              : t("publish.schedule.anyway")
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
      <div className="publish-stopped" ref={notice}>
        {failed?.entry && count > 1 && !savedSince(error) ? <p className="publish-failed-at">{t("publish.failedAt", { title: titleOf(failed.entry) })}</p> : null}
        {savedSince(error) && failed?.entry ? (
          <Notice tone="warning" role="alert" testId="publish-changed">
            <p>{t("publish.changedMoving", { title: titleOf(failed.entry) })}</p>
          </Notice>
        ) : refusesEnd(error, ending !== null) ? (
          <EndRefusal error={error} title={titleOf(opened)} act={endAct(error)} />
        ) : isAroniaError(error) ? (
          <PublishProblems
            error={error}
            changeset={made !== null && failed?.entry === null ? made.id : null}
            entry={failed?.entry ?? undefined}
            onLanguageAdded={onLanguageAdded}
          />
        ) : (
          <ProblemNotice error={error} />
        )}
        {made !== null ? (
          <Notice tone="info" testId="publish-request-made">
            <p>
              {i18n.rich(move.current.unsure ? "publish.madeUnsure" : madeKey(move.current.moved.size, going.filter((e) => !move.current.moved.has(e)).length, asking ? "review" : (failed?.goal ?? "schedule")), {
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
  const endFields = !offersEnd ? null : (
    <EndTimeFields end={end} scope={endScope} beside={view === "schedule" ? when : null} title={count > 1 ? title : null} hasOne={ends.length > 0} isDisabled={busy !== null} isSettled={underway}>
      {endRefused !== null && end.on ? <EndRefusal error={endRefused} title={title} act={endAct(endRefused)} /> : null}
    </EndTimeFields>
  );
  // It comes off the site as planned before what is scheduled here puts it back, and that has no end of its own.
  const sooner = view === "schedule" && offersEnd && when.iso !== null ? ends.filter((e) => Date.parse(e.at) < Date.parse(when.iso!)) : [];
  const goesFirst =
    sooner.length === 0 ? null : (
      <Notice tone="info" role="status" testId="publish-ends-first">
        <p>{t(end.on ? "end.goesFirst.ends" : "end.goesFirst", { end: endsText(sooner, i18n), when: formatInZone(when.iso!, when.zone, i18n.lang) })}</p>
      </Notice>
    );
  const names = (
    <ul className="publish-names" data-testid="publish-names">
      {going.map((e) => (
        <li key={e}>{titleOf(e)}</li>
      ))}
    </ul>
  );

  const editOf = (entry: string) => [...mine.items, ...others.items].find((e) => e.id === entry);
  const rowOf = (entry: string, edit: Edit | undefined): ReactNode => (
    <PublishRow
      key={entry}
      entry={entry}
      title={titleOf(entry)}
      model={model}
      type={known.get(entry)?.type ?? type.key}
      edit={edit}
      part={partOf(entry)}
      ends={entry === opened ? endsAfter : null}
      isTicked={ticked.has(entry)}
      isChecking={checks.checking}
      isDisabled={busy !== null || underway}
      onTick={(on) => tick(entry, on)}
      rest={chosen.length < 2 ? null : needsApproval ? "ask" : "publish"}
      needs={(partOf(entry)?.needs ?? []).map((need) => ({ ...need, title: (need.way.kind === "changeset" ? need.way.entryTitle : null) ?? titleOf(need.target), type: known.get(need.target)?.type ?? null }))}
      showsLanguage={(sites.find((s) => s.id === site)?.locales.length ?? 2) > 1}
      lacks={(partOf(entry)?.lacks ?? []).filter((lack) => !lack.follows && !ticked.has(lack.target)).map((lack) => ({ ...lack, title: (lack.way.kind === "changeset" ? lack.way.entryTitle : null) ?? titleOf(lack.target) }))}
      place={under.has(entry) ? placeOf(entry, under.get(entry)!) : null}
      onBring={bring}
      onLanguageAdded={onLanguageAdded}
      extra={
        entry === opened && choosesLanguages && !needsApproval && answered?.languages !== undefined ? (
          <PublishLanguages
            entry={opened}
            locales={locales}
            checks={answered.languages}
            chosen={chosenLanguages}
            onChange={chooseLanguage}
            onLanguageAdded={onLanguageAdded}
            disabled={busy !== null}
          />
        ) : null
      }
    >
      {[...under].filter(([, by]) => by === entry).map(([target]) => rowOf(target, editOf(target)))}
    </PublishRow>
  );
  const placeOf = (entry: string, by: string) => {
    const kind = model.types.get(known.get(entry)?.type ?? "")?.assetKind;
    return t(kind === "image" ? "publish.goesWith.image" : kind === "video" ? "publish.goesWith.video" : "publish.goesWith.file", { title: titleOf(by) });
  };
  const listOf = (id: "mine" | "others", heading: string, all: EditsList, hint?: string): ReactNode => {
    const list = { ...all, items: all.items.filter((edit) => !under.has(edit.id)) };
    return list.items.length === 0 && !list.more && list.error === null && !(id === "others" && list.loading) ? null : (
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
  };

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
              {addedLanguages.map((added) => (
                <LanguageAddedNotice key={`${added.target}-${added.locale}`} added={added} />
              ))}
              {view === "pick" ? (
                <>
                  {needsApproval ? (
                    <>
                      <Notice tone="info" testId="publish-needs-approval">
                        <p>{t(mayAsk ? "publish.request.text" : "publish.request.cannot")}</p>
                      </Notice>
                      {whoCanApprove}
                    </>
                  ) : nothingToTick ? null : (
                    <p>{t("publish.pick.text")}</p>
                  )}
                  {needsApproval && choosesLanguages ? (
                    <p className="field-hint publish-languages-all" data-testid="publish-languages-all">
                      {t("publish.languages.all")}
                    </p>
                  ) : null}
                  {answer?.kind === "unsaved" || answer?.kind === "failed" ? (
                    <Notice tone="warning" role="alert" testId={answer.kind === "unsaved" ? "publish-unsaved" : "publish-check-failed"}>
                      <p>{t(answer.kind === "unsaved" ? "publish.unsaved" : "publish.checkFailed")}</p>
                      <Button size="sm" onPress={() => checks.ask(question)} isDisabled={busy !== null || checks.checking} data-testid="publish-again">
                        {t("publish.request.retry")}
                      </Button>
                    </Notice>
                  ) : null}
                  {changed !== null ? (
                    <div ref={notice}>
                      <Notice tone="warning" role="alert" testId="publish-changed">
                        {changed.length === 0 ? <p>{t(answered !== null && answered.refused === null ? "publish.changedAround" : "publish.rechecked")}</p> : null}
                        {edited.length > 0 ? <p>{t("publish.changedSince", { list: i18n.list(edited.map((c) => titleOf(c.entry))) })}</p> : null}
                        {movedTo.map((c) => (
                          <p key={c.entry}>{t("publish.movedSince", { title: titleOf(c.entry), address: i18n.list(c.addresses ?? []) })}</p>
                        ))}
                        {movedTo.length > 0 ? <p>{t("publish.movedSince.text")}</p> : null}
                      </Notice>
                    </div>
                  ) : null}
                  {!answered?.refused || ticked.size === 0 || (endRefused !== null && end.on) ? null : endRefused !== null ? <EndRefusal error={endRefused} title={title} act={endAct(endRefused)} /> : <PublishProblems error={answered.refused} changeset={null} entry={chosen.length === 1 ? chosen[0] : undefined} />}
                  <ul className="publish-rows publish-here" data-testid="publish-here">
                    {[opened, ...extra].map((e) => rowOf(e, undefined))}
                  </ul>
                  {endFields}
                  {needsApproval && mayAsk ? askFields : null}
                  {listOf("mine", t("publish.mine"), mine)}
                  {listOf("others", t("publish.others"), others, t("publish.othersText"))}
                </>
              ) : view === "ask" ? (
                <>
                  <p>{t("publish.request.text")}</p>
                  {whoCanApprove}
                  {names}
                  {choosesLanguages ? (
                    <p className="field-hint publish-languages-all" data-testid="publish-languages-all">
                      {t("publish.languages.all")}
                    </p>
                  ) : null}
                  {endFields}
                  {askFields}
                </>
              ) : view === "schedule" ? (
                <>
                  <p>{t("publish.schedule.text")}</p>
                  {names}
                  {choosesLanguages ? (
                    <p className="field-hint publish-languages-all" data-testid="publish-languages-all">
                      {t("publish.languages.all")}
                    </p>
                  ) : null}
                  {endFields === null ? (
                    <ScheduleFields when={when} />
                  ) : (
                    <fieldset className="end-when">
                      <legend className="field-label">{t("end.goesLive")}</legend>
                      <ScheduleFields when={when} />
                    </fieldset>
                  )}
                  {when.passed() ? (
                    <Notice tone="warning" role="alert" testId="publish-schedule-passed">
                      <p>{t("publish.schedule.passed")}</p>
                    </Notice>
                  ) : null}
                  {goesFirst}
                  {endFields}
                </>
              ) : "noticed" in view ? (
                <Notice tone="warning" role="alert" testId="publish-request-languages" title={t("changeset.warning.title")}>
                  {matchedWarningTexts(view.noticed, i18n).map((text, i) => (
                    <p key={i}>{text}</p>
                  ))}
                </Notice>
              ) : "leased" in view ? (
                <Notice tone="warning" role="alert" testId="publish-request-leased" title={t("publish.request.leasedTitle")}>
                  <WhoEdits entries={[...new Set(view.leased.map((w) => w.entry))].map((id) => ({ id, title: titleOf(id) }))} layers={SHARED_DRAFT} />
                  {(view.notices ?? []).map((w, i) => (
                    <p key={`notice-${i}`}>{matchedWarningTexts([w], i18n)[0]}</p>
                  ))}
                  <p>{t("publish.request.leasedText")}</p>
                </Notice>
              ) : (
                <LapseNotice lapse={view.lapse} />
              )}
            </div>
            <div className="dialog-actions">
              {lacks.length > 0 && count > 0 ? (
                <div className="publish-missing" role="status">
                  <NotLiveNotice items={lacks} named={(e) => ({ title: titleOf(e), type: known.get(e)?.type ?? null })} model={model} changeset={null} />
                </div>
              ) : null}
              {withoutText.length > 0 && count > 0 ? (
                <div className="publish-missing">
                  <WithoutTextNotice items={withoutText} named={(e) => ({ title: titleOf(e), type: known.get(e)?.type ?? null })} model={model} changeset={null} />
                </div>
              ) : null}
              {view === "pick" || (underway && typeof view !== "object") ? (
                <Button onPress={close} isDisabled={busy !== null}>
                  {nothingToTick || underway ? t("common.close") : t("common.cancel")}
                </Button>
              ) : (
                <Button onPress={() => setView(typeof view === "object" && view.goal.kind === "schedule" ? "schedule" : "pick")} isDisabled={busy !== null} data-testid="publish-back">
                  {t("common.back")}
                </Button>
              )}
              {view === "pick" && !nothingToTick && maySchedule ? (
                <Button icon="clock" onPress={() => setView("schedule")} isDisabled={busy !== null || !canMove || !clear || endRefused !== null} data-testid="publish-schedule">
                  {t("manage.schedule")}
                </Button>
              ) : null}
              {view === "pick" && !nothingToTick && mayAsk && !needsApproval ? (
                <Button icon="review" onPress={() => setView("ask")} isDisabled={busy !== null || !canMove || !clear} data-testid="publish-ask">
                  {t("publish.request.open")}
                </Button>
              ) : null}
              {nothingToTick && view === "pick" ? null : (
                <Button
                  variant="primary"
                  icon={asking ? "review" : view === "schedule" ? "clock" : "check"}
                  onPress={main}
                  isDisabled={mainDisabled}
                  {...(noLanguageChosen && !asking ? { "aria-describedby": languagesNoteId } : {})}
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

/** Where what was ticked is, after a step failed. */
function madeKey(moved: number, waiting: number, goal: Goal["kind"]) {
  if (moved === 0) return "publish.request.made" as const;
  if (waiting > 0) return "publish.request.madeSome" as const;
  return ({ review: "publish.request.madeMoved", schedule: "publish.schedule.madeMoved", publish: "publish.do.madeMoved" } as const)[goal];
}

/** One entry: its tick, whose edit it is, and once ticked what publishing it does or why it can't. */
function PublishRow({
  entry,
  title,
  model,
  type,
  edit,
  part,
  ends,
  isTicked,
  isChecking,
  isDisabled,
  onTick,
  rest,
  needs,
  lacks,
  place,
  showsLanguage,
  onBring,
  onLanguageAdded,
  extra = null,
  children,
}: {
  entry: string;
  title: string;
  model: FormModel;
  type: string;
  edit: Edit | undefined;
  /** Its part of the answer: none while it isn't ticked, or not checked yet. */
  part: Part | undefined;
  /** Every language's end time, where they are known (the opened entry's); else the answer's, which has one language's. */
  ends: ((until: Until | null) => EndTime[]) | null;
  isTicked: boolean;
  isChecking: boolean;
  isDisabled: boolean;
  onTick: (on: boolean) => void;
  /** What unticking it lets the others do (null: there are none). */
  rest: "publish" | "ask" | null;
  needs: readonly (Need & { title: string; type: string | null })[];
  /** What it refers to that won't be on the site, but for the media under it. */
  lacks: readonly (Lack & { title: string })[];
  /** What it is to the entry it stands under, in words. */
  place: string | null;
  /** Whether a language says something: the site has several. */
  showsLanguage: boolean;
  onBring: (entries: readonly string[]) => void;
  /** A missing language was added to a target from this row. */
  onLanguageAdded: (info: AddedLanguage) => void;
  /** A matched list's language choice, under this entry's facts. */
  extra?: ReactNode;
  /** The media that goes with it. */
  children: ReactNode[];
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const about = useId();
  const why = useId();
  const targetLanguageProblem = useTargetLanguageProblem(part?.refusal ?? null, null);
  const isStopped = stopped(part);
  const bring = needs.filter((need) => need.way.kind === "tick").map((need) => need.target);
  const ready = lacks.filter((lack) => lack.way.kind === "tick").map((lack) => lack.target);
  const untick = rest === null ? null : <p data-testid="publish-untick">{t(rest === "ask" ? "publish.untick.ask" : "publish.untick")}</p>;
  // The admin itself is a client too: only another one (an agent, the CLI) is worth naming.
  const adminClient = useAdminClient();
  const last = edit?.lastEdit;
  const by = last?.by;
  return (
    <li className="publish-row" data-testid="publish-row" data-entry={entry} data-state={isTicked ? stateOf(part) : undefined}>
      <CheckboxField isSelected={isTicked} onChange={onTick} isDisabled={isDisabled} describedBy={isStopped ? `${about} ${why}` : about}>
        <span className="publish-row-title">{title}</span>
      </CheckboxField>
      <div id={about} className="publish-row-about">
        <p className="muted publish-row-meta">
          <span>{place ?? typeLabel(model, type)}</span>
          {edit?.status === "unpublished" ? <span>{t("publish.notLive")}</span> : null}
          {by ? (
            <span>
              {actorWithClient(by, i18n, adminClient)}, <RelativeTime value={last?.at} />
            </span>
          ) : null}
        </p>
        {part?.nothing ? <p data-testid="publish-nothing">{t("publish.entry.nothing", { title })}</p> : null}
        {part?.publishes ? <Facts publishes={part.publishes} ends={ends !== null ? ends(part.publishes.until) : endTimes(part.publishes.until ?? edit, (part.publishes.until ?? edit)?.locale)} model={model} type={type} hideLanguages={extra !== null} /> : null}
        {extra}
      </div>
      {isTicked && part === undefined && isChecking ? <Loading label={t("publish.checking")} /> : null}
      {isStopped ? (
        <div id={why} className="publish-row-why">
          {part!.refusal !== null ? (
            <ProblemNotice {...(targetLanguageProblem ? { problem: targetLanguageProblem } : { error: part!.refusal })}>
              <ProblemList errors={part!.problems} changeset={null} entry={entry} inRow onLanguageAdded={onLanguageAdded} />
              {untick}
            </ProblemNotice>
          ) : part!.problems.length > 0 ? (
            <Notice tone="danger" role="alert" title={t("publish.stopped")} testId="publish-stopped">
              <ProblemList errors={part!.problems} changeset={null} entry={entry} inRow onLanguageAdded={onLanguageAdded} />
              {needs.length === 0 ? untick : null}
            </Notice>
          ) : null}
          {part!.gone ? (
            <Notice tone="warning" role="alert" testId="publish-gone">
              <p>{t("publish.gone")}</p>
              {untick}
            </Notice>
          ) : null}
          {part!.away.length > 0 ? (
            <Notice tone="warning" role="alert" testId="publish-away">
              <p>
                {i18n.rich("publish.away", {
                  list: i18n.richList(
                    part!.away.map((c) => (
                      <Link key={c.id} to="/changesets/$id" params={{ id: c.id }} search={{}}>
                        {c.title}
                      </Link>
                    )),
                  ),
                })}
              </p>
              {untick}
            </Notice>
          ) : null}
          {needs.length > 0 ? (
            <Notice tone="warning" role="alert" testId="publish-needs">
              {needs.map((need) => (
                <p key={need.target} data-way={need.way.kind}>
                  <NeedText need={need} model={model} showsLanguage={showsLanguage} />
                </p>
              ))}
              {bring.length > 0 ? (
                <Button size="sm" onPress={() => onBring(bring)} isDisabled={isDisabled || isChecking} data-testid="publish-tick-with">
                  {t("publish.needs.tick", { count: bring.length })}
                </Button>
              ) : null}
              {untick}
            </Notice>
          ) : null}
        </div>
      ) : null}
      {lacks.length > 0 ? (
        <Notice tone="info" testId="publish-lacks">
          {lacks.map((lack) => (
            <p key={lack.target} data-way={lack.way.kind}>
              <LackText lack={lack} model={model} showsLanguage={showsLanguage} />
            </p>
          ))}
          {ready.length > 0 ? (
            <Button size="sm" onPress={() => onBring(ready)} isDisabled={isDisabled || isChecking} data-testid="publish-tick-lacks">
              {t("publish.lacks.tick", { count: ready.length })}
            </Button>
          ) : null}
        </Notice>
      ) : null}
      {children.length > 0 ? <ul className="publish-rows publish-along">{children}</ul> : null}
    </li>
  );
}

function stateOf(part: Part | undefined): string {
  if (part === undefined) return "checking";
  if (part.nothing) return "nothing";
  if (stopped(part)) return "stopped";
  return part.approval ? "approval" : part.publishes ? "ready" : "clear";
}

/**
 * The languages of a matched-list entry, each by its own dry run: the ready ones with changes are ticked to publish,
 * the others named as left out with the core's reason. Only what the person ticks is sent (`locales`).
 */
function PublishLanguages({ entry, locales, checks, chosen, onChange, onLanguageAdded, disabled }: { entry: string; locales: readonly string[]; checks: ReadonlyMap<string, LanguageCheck>; chosen: ReadonlySet<string>; onChange: (locale: string, on: boolean) => void; onLanguageAdded: (info: AddedLanguage) => void; disabled: boolean }) {
  const i18n = useI18n();
  const { t } = i18n;
  const baseId = useId();
  const fieldOfPointer = (pointer: string | null | undefined): string | null => {
    if (!pointer || !pointer.startsWith("/fields/")) return null;
    return pointer.split("/")[2] ?? null;
  };
  const reasonFor = (locale: string, check: LanguageCheck | undefined): { text: string; field: string | null } => {
    const error = check?.error ?? null;
    if (error === null) return { text: t("publish.languages.notReady"), field: null };
    const errors = error.fieldErrors.filter((e) => (e.entry === undefined || e.entry === entry) && (e.locale === locale || e.locale === null || e.locale === undefined));
    const missing = errors.filter((e) => e.code === "requiredMissing");
    if (missing.length > 0) return { text: t("publish.languages.missing", { count: missing.length }), field: fieldOfPointer(missing[0]?.pointer) };
    const first = errors[0];
    if (first !== undefined) {
      if (first.code === "missingPermission") return { text: t("publish.languages.noPermission"), field: fieldOfPointer(first.pointer) };
      if (first.code === "targetLanguageMissing") return { text: t("reason.targetLanguageMissing.text"), field: fieldOfPointer(first.pointer) };
      if (["requiredRefNotLive", "parentNotLive", "refNotLive"].includes(first.code)) {
        return { text: t("publish.languages.refNotLive"), field: fieldOfPointer(first.pointer) };
      }
      return { text: errorText(first, i18n, null), field: fieldOfPointer(first.pointer) };
    }
    if (error.reason === "missingPermission") return { text: t("publish.languages.noPermission"), field: null };
    if (error.reason !== null && ["requiredRefNotLive", "parentNotLive"].includes(error.reason)) {
      return { text: t("publish.languages.refNotLive"), field: null };
    }
    return { text: error.detail ?? t("publish.languages.notReady"), field: null };
  };
  const canPublish = (locale: string): boolean => {
    const check = checks.get(locale);
    return check?.ready === true && check.pending === true;
  };
  const readyCount = locales.filter(canPublish).length;
  const anyUnready = locales.some((locale) => checks.get(locale)?.ready === false);
  const note =
    readyCount === 0
      ? anyUnready
        ? t("publish.languages.noneReady")
        : t("publish.languages.nonePending")
      : chosen.size === 0
        ? t("publish.languages.unchosen")
        : null;
  return (
    <fieldset className="publish-languages" data-testid="publish-languages">
      <legend className="field-label">{t("publish.languages")}</legend>
      <p className="field-hint">{t("publish.languages.text")}</p>
      <ul className="publish-language-list">
        {locales.map((locale) => {
          const check = checks.get(locale);
          const hasChanges = check?.ready === true && check.pending === true;
          const noChanges = check?.ready === true && check.pending === false;
          const whyId = `${baseId}-${locale}-why`;
          const language = i18n.languageName(locale);
          const reason = hasChanges ? null : noChanges ? { text: t("publish.languages.noChanges"), field: null } : reasonFor(locale, check);
          return (
            <li key={locale} className="publish-language" data-locale={locale} data-ready={hasChanges ? "true" : "false"} data-testid={`publish-language-${locale}`}>
              <CheckboxField isSelected={hasChanges && chosen.has(locale)} onChange={(on) => onChange(locale, on)} isDisabled={!hasChanges || disabled} {...(hasChanges ? {} : { describedBy: whyId })}>
                {language}
              </CheckboxField>
              {reason === null ? null : (
                <p className="field-hint publish-language-why" id={whyId} data-testid={`publish-language-left-out-${locale}`}>
                  {reason.field === null ? (
                    reason.text
                  ) : (
                    <Link to="/entries/$id" params={{ id: entry }} search={{ locale, field: reason.field }} className="text-link">
                      {reason.text}
                    </Link>
                  )}
                </p>
              )}
              {check?.error ? <TargetLanguageFixes errors={check.error.fieldErrors.filter((e) => (e.entry ?? entry) === entry)} onLanguageAdded={onLanguageAdded} /> : null}
            </li>
          );
        })}
      </ul>
      {note === null ? null : (
        <p className="field-hint" id="publish-languages-note" data-testid={readyCount === 0 ? (anyUnready ? "publish-languages-none" : "publish-languages-empty") : "publish-languages-unchosen"}>
          {note}
        </p>
      )}
    </fieldset>
  );
}

/** An entry named by its type, linked where its edits are. */
function useEntryName({ way, target, locales, title, type }: Need & { title: string; type: string | null }, model: FormModel, showsLanguage: boolean) {
  const i18n = useI18n();
  const link = (
    <Link to="/entries/$id" params={{ id: target }} search={{ ...(way.kind === "changeset" ? { changeset: way.id } : {}), ...(showsLanguage && locales.length > 0 ? { locale: locales[0]! } : {}) }}>
      {title}
    </Link>
  );
  return {
    entry: type === null ? link : i18n.rich("publish.needsNamed", { type: asNoun(typeLabel(model, type)), title: link }),
    languages: showsLanguage && locales.length > 0 ? i18n.list(locales.map((l) => i18n.languageName(l, true))) : null,
  };
}

/** What an entry needs on the site, by its name, and where that is. */
function NeedText({ need, model, showsLanguage }: { need: Need & { title: string; type: string | null }; model: FormModel; showsLanguage: boolean }) {
  const i18n = useI18n();
  const { entry, languages } = useEntryName(need, model, showsLanguage);
  return (
    <>
      {languages === null ? i18n.rich("publish.needs", { entry }) : i18n.rich("publish.needs.in", { entry, languages })} {need.way.kind === "tick" ? i18n.t("publish.needs.edits") : <WayText way={need.way} />}
    </>
  );
}

/** What an entry refers to that won't be on the site, and what to do about it. */
function LackText({ lack, model, showsLanguage }: { lack: Lack & { title: string }; model: FormModel; showsLanguage: boolean }) {
  const i18n = useI18n();
  const { t } = i18n;
  const adminClient = useAdminClient();
  const { entry, languages } = useEntryName(lack, model, showsLanguage);
  return (
    <>
      {languages === null ? i18n.rich("publish.lacks", { entry }) : i18n.rich("publish.lacks.in", { entry, languages })}{" "}
      {lack.way.kind !== "tick" ? (
        <WayText way={lack.way} />
      ) : lack.by !== null ? (
        t("publish.lacks.theirs", { who: actorWithClient(lack.by, i18n, adminClient) })
      ) : lack.asks ? (
        t("publish.lacks.asks")
      ) : (
        t("publish.needs.edits")
      )}
    </>
  );
}

/** Where what would put an entry on the site is, when ticking it won't do. */
function WayText({ way }: { way: Exclude<Way, { kind: "tick" }> }) {
  const i18n = useI18n();
  if (way.kind === "stopped") return i18n.t("publish.needs.stopped", { problem: errorText(way.error, i18n) });
  if (way.kind === "nothing") return i18n.t("publish.needs.nothing");
  return i18n.rich("publish.needs.changeset", {
    changeset: (
      <Link to="/changesets/$id" params={{ id: way.id }} search={{}}>
        {way.title}
      </Link>
    ),
  });
}

/** What a dry run says publishing does: the languages, the fields that change, the address and when it comes off the site again. */
function Facts({ publishes, ends, model, type, hideLanguages = false }: { publishes: NonNullable<Part["publishes"]>; ends: readonly EndTime[]; model: FormModel; type: string; hideLanguages?: boolean }) {
  const i18n = useI18n();
  const { t } = i18n;
  const def = model.types.get(type);
  const builtIn = builtInLabel(t);
  const fields = [...new Set(publishes.changes.map((c) => topField(c.path)))].map((key) => {
    const field = def?.fields.find((f) => f.key === key);
    return field ? fieldLabel(model, { type }, field, builtIn) : key;
  });
  const parts = publishes.published.parts ?? [];
  const locales = parts.flatMap((p) => (p.locale ? [i18n.languageName(p.locale)] : []));
  const invariant = parts.some((p) => p.locale === null) && def?.localized === true;
  const routes = publishes.published.routes;
  return (
    <dl className="publish-facts" data-testid="publish-facts">
      {!hideLanguages && (locales.length > 0 || invariant) ? (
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
      {ends.length > 0 ? (
        <>
          <dt>{t("publishUntil.label")}</dt>
          <dd data-testid="publish-until">
            {ends.map((end) => (
              <p key={end.locale ?? ""}>{endText(end, i18n)}</p>
            ))}
          </dd>
        </>
      ) : null}
    </dl>
  );
}
