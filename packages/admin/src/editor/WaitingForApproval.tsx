// What an entry in a changeset that waits for approval, has it, or was sent back says over the bar
// (docs/spec/13-admin.md#where-edits-go), and what one open in the shared draft says of its changes there: who asked, approved or sent it back (and what they said) and since when, what editing does meanwhile, and the way to the review. It says what `changesets.get` says.
import { useQueries, useQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useEffect } from "react";
import { mayRun, useAccess, useAdminClient, useApp, useIsMe, useWorkingIn, type ChangesetRecord } from "../app.js";
import { approversText, type Approvers } from "../components/Approvers.js";
import { Icon } from "../components/icons.js";
import { Button, RelativeTime } from "../components/ui.js";
import { useWorkingChangeset } from "../components/WorkingIn.js";
import { useI18n } from "../i18n/i18n.js";
import { actorWithClient, changesetTitle, returnedOf, type ActorLike } from "../model/review.js";
import type { EditorTarget } from "./session.js";

export interface Approval {
  state: "waiting" | "approved" | "returned";
  /** Who asked, who approved last, or who sent it back. */
  by: ActorLike;
  at: string;
  /** The person asked themselves. */
  mine: boolean;
  /** What they said as they asked or sent it back. */
  comment: string | null;
  /** Who can approve it, while it waits and the core says. */
  approvers: Approvers | null;
}

/** The changeset's approval, for the entry open in it; null while nobody was asked, once it is scheduled or finished, or outside a changeset. */
export function useApproval(changeset: string | null): Approval | null {
  const { data } = useWorkingChangeset();
  const isMe = useIsMe();
  const known = !useAccess().isPending;
  if (!known || changeset === null || !data || data.id !== changeset) return null;
  const asked = data.review?.requested ?? null;
  const mine = asked !== null && isMe(asked.by);
  const returned = returnedOf(data);
  if (returned) return { state: "returned", by: returned.by, at: returned.at, mine, comment: returned.comment, approvers: null };
  if (data.state === "in_review") return asked ? { state: "waiting", by: asked.by, at: asked.at, mine, comment: asked.comment ?? null, approvers: data.review.approvers ?? null } : null;
  if (data.state !== "approved") return null;
  const approved = data.review?.approvals?.filter((a) => a.current).at(-1);
  return approved ? { state: "approved", by: approved.by, at: approved.at, mine, comment: null, approvers: null } : null;
}

/** Said by a screen reader when the approval changes. The note beside it has a time that is written anew each minute, so it isn't said. */
export function ApprovalSays({ changeset }: { changeset: string }) {
  const { t } = useI18n();
  const approval = useApproval(changeset);
  return (
    <div role="status" className="visually-hidden" data-testid="approval-says">
      {approval === null ? null : t(`approval.says.${approval.state}`)}
    </div>
  );
}

/** `onTakeBack`: what the person asked can be taken back here; null where it can't. */
export function ApprovalNote({ changeset, canWrite, onTakeBack = null }: { changeset: string; canWrite: boolean; onTakeBack?: (() => void) | null }) {
  const i18n = useI18n();
  const { t, rich } = i18n;
  const approval = useApproval(changeset);
  const adminClient = useAdminClient();
  const reviews = useAccess().data?.approve === true;
  if (approval === null) return null;
  const { state, mine } = approval;
  const when = <RelativeTime value={approval.at} />;
  return (
    <div className="editor-note approval-note" data-testid="approval-note" data-state={state}>
      <Icon name={state === "approved" ? "check" : state === "returned" ? "pencil" : "review"} />
      <p className="editor-note-text">
        <span>
          <strong className="editor-note-title">
            {state === "waiting" && mine ? rich("approval.asked", { when }) : rich(state === "approved" ? "approval.approved" : state === "returned" ? "approval.returned" : "approval.askedBy", { who: actorWithClient(approval.by, i18n, adminClient), when })}
          </strong>{" "}
          {state === "waiting" && mine && (approval.approvers ? !approval.approvers.you : !reviews) ? approval.approvers ? `${approversText(approval.approvers, i18n)}${canWrite ? ` ${t("approvers.goOn")}` : ""}` : t(canWrite ? "approval.editorDecides.edit" : "approval.editorDecides") : canWrite && state !== "returned" ? t(state === "approved" ? "approval.editDrops" : "approval.editGoesOn") : null}
        </span>
        {approval.comment ? (
          <q className="approval-comment" data-testid="approval-comment">
            {approval.comment}
          </q>
        ) : null}
      </p>
      {state === "waiting" && mine && onTakeBack !== null ? (
        <Button size="sm" onPress={onTakeBack} data-testid="approval-take-back">
          {t("approval.takeBack")}
        </Button>
      ) : null}
      <Link to="/changesets/$id" params={{ id: changeset }} className="button button-secondary button-sm" data-testid="approval-review">
        {t(state === "returned" ? "approval.open" : mine ? "approval.seeSent" : reviews && state === "waiting" ? "approval.review" : "approval.open")}
      </Link>
    </div>
  );
}

/** An entry's work in a changeset that was sent, seen from the shared draft. */
export interface SentWork {
  id: string;
  state: "in_review" | "approved" | "scheduled";
  /** The whole changeset, once it is read. */
  changeset: ChangesetRecord | null;
  /** Its name as `drafts.list` gives it. */
  layer: { title: string; kind: string; owner: ActorLike };
  /** It takes the entry off the site when it goes live. */
  takenDown: boolean;
  /** The languages it changes, where it changes nothing in the one that is open. */
  elsewhere: readonly string[];
  /** The shared draft has changes that are newer than what is scheduled. */
  newer: boolean;
}

/** What the bar says in place of "Nothing to publish" while work is on its way. */
export const SENT_WORDS = { in_review: "review.bar.waiting", approved: "state.approved", scheduled: "state.scheduled" } as const;

const REFRESH_MS = 30_000;

/** How many scheduled changesets are read to see whether one takes the entry off the site: the ones that go live first. */
const SCHEDULED_READ = 20;

/** What a scheduled changeset records about an entry without a draft of it, in this language: taken off the site, or another change (a move). */
function recorded(changeset: ChangesetRecord, target: EditorTarget): "takenDown" | "change" | null {
  const changes = (changeset.entries.find((e) => e.id === target.entry)?.changes ?? []).filter((c) => c.locale === null || c.locale === target.locale);
  return changes.some((c) => c.kind === "unpublish" || c.kind === "delete") ? "takenDown" : changes.length > 0 ? "change" : null;
}

/**
 * The entry's changes that wait for approval, have it or are scheduled, for the entry open in the shared draft. They are read
 * again while there are any. `drafts.list` has only drafts, so what a scheduled changeset records without one (that a page is
 * taken off the site) is read from the scheduled changesets themselves.
 */
export function useSentWork(target: EditorTarget): readonly SentWork[] {
  const { api } = useApp();
  const access = useAccess();
  const inShared = target.changeset === null && !access.isPending;
  const enabled = inShared && mayRun(access.data, "drafts.list");
  const drafts = useQuery({
    // With the changesets, so that whatever refreshes those refreshes this.
    queryKey: ["changesets", "of-entry", target.entry],
    queryFn: () => api.call("drafts.list", { entry: target.entry }),
    enabled,
    retry: false,
    refetchInterval: (query) => (query.state.data?.items.some((d) => d.changeset !== null && d.changeset.state in SENT_WORDS) ? REFRESH_MS : false),
  });
  const reads = inShared && mayRun(access.data, "changesets.list") && mayRun(access.data, "changesets.get");
  const scheduled = useQuery({
    queryKey: ["changesets", "scheduled-first"],
    queryFn: () => api.call("changesets.list", { state: "scheduled", sort: "publishAt", limit: SCHEDULED_READ }),
    enabled: reads,
    retry: false,
    staleTime: REFRESH_MS,
  });
  const layers = new Map<string, SentWork["layer"] & { state: string; locales: (string | null)[] }>();
  for (const d of enabled ? (drafts.data?.items ?? []) : []) {
    if (d.changeset === null || !(d.changeset.state in SENT_WORDS)) continue;
    const layer = layers.get(d.changeset.id) ?? { ...d.changeset, locales: [] };
    layer.locales.push(d.locale);
    layers.set(d.changeset.id, layer);
  }
  for (const c of reads ? (scheduled.data?.items ?? []) : []) if (!layers.has(c.id)) layers.set(c.id, { ...c, locales: [] });
  const records = useQueries({
    queries: [...layers].map(([id, { locales }]) => ({
      queryKey: ["changeset", id, "get"],
      queryFn: () => api.call("changesets.get", { changeset: id }),
      staleTime: REFRESH_MS,
      refetchInterval: locales.length > 0 ? REFRESH_MS : (false as const),
      retry: false,
    })),
  });
  const newer = drafts.data?.items.some((d) => d.changeset === null && d.changedFields.length > 0) === true;
  return [...layers].flatMap(([id, { locales, ...layer }], i): SentWork[] => {
    const changeset = records[i]?.data ?? null;
    const state = changeset?.state ?? layer.state;
    if (!(state in SENT_WORDS)) return [];
    const found = changeset === null ? null : recorded(changeset, target);
    const here = locales.some((l) => l === null || l === target.locale) || found !== null;
    if (!here && locales.length === 0) return [];
    return [{ id, state: state as SentWork["state"], changeset, layer, takenDown: found === "takenDown" && state === "scheduled", newer: newer && state === "scheduled" && locales.length > 0 && found !== "takenDown", elsewhere: here ? [] : locales.filter((l) => l !== null) }];
  });
}

/** Over the bar, in the shared draft: the entry's changes that aren't seen here because they wait or are scheduled, and the way to them. */
export function SentNotes({ work, target, title: name, canWrite, hasChanges = false, onUpdate = null }: {
  work: readonly SentWork[];
  target: EditorTarget;
  title: string;
  canWrite: boolean;
  /** The open form has changes that aren't on the site. */
  hasChanges?: boolean;
  /** Takes the newer changes into what is scheduled; null where the person can't. */
  onUpdate?: ((request: { id: string; title: string }) => void) | null;
}) {
  const i18n = useI18n();
  const { t, rich } = i18n;
  const isMe = useIsMe();
  const adminClient = useAdminClient();
  const reviews = useAccess().data?.approve === true;
  const { left, dismissLeft } = useWorkingIn();
  // The line about the changeset the person just left says less than this does.
  const saidHere = left !== null && work.some((w) => w.id === left.id && w.changeset !== null);
  useEffect(() => {
    if (saidHere) dismissLeft();
  }, [saidHere, dismissLeft]);
  return (
    <div role="status" className="sent-notes">
      {work.map(({ id, state, changeset, layer, takenDown, elsewhere, newer }) => {
        const title = elsewhere.length > 0 ? t("sent.titleIn", { title: name, language: i18n.list(elsewhere.map((l) => i18n.languageName(l, true))) }) : name;
        const asked = changeset?.review?.requested ?? null;
        const mine = asked !== null && isMe(asked.by);
        const at = changeset?.publishAt ?? null;
        const link = (
          <Link to="/changesets/$id" params={{ id }} search={{}} className="text-link">
            {changesetTitle(changeset ?? layer, i18n)}
          </Link>
        );
        const isBehind = state === "scheduled" && !takenDown && (newer || (hasChanges && elsewhere.length === 0));
        const goesOn = state !== "scheduled" && canWrite && (mine || !reviews);
        return (
          <div key={id} className="editor-note approval-note" data-testid="sent-note" data-state={state}>
            <Icon name={state === "scheduled" ? "clock" : state === "approved" ? "check" : "review"} />
            <p className="editor-note-text">
              <span>
                <strong className="editor-note-title">
                  {takenDown ? (at ? t("sent.takenDown", { title, when: i18n.dateTime(at) }) : t("sent.takenDownPlain", { title })) : state === "scheduled" ? (at ? t("sent.scheduled", { title, when: i18n.dateTime(at) }) : t("sent.scheduledPlain", { title })) : t(state === "approved" ? "sent.approved" : mine ? "sent.waiting.mine" : "sent.waiting", { title })}
                </strong>{" "}
                {state === "in_review" && asked
                  ? rich(mine ? "sent.asked.mine" : "sent.asked", { who: actorWithClient(asked.by, i18n, adminClient), when: <RelativeTime value={asked.at} />, changeset: link })
                  : rich(takenDown ? "sent.takenDownIn" : "sent.in", { changeset: link })}{" "}
                {state === "in_review" && mine && changeset?.review.approvers && !changeset.review.approvers.you ? `${approversText(changeset.review.approvers, i18n)} ` : null}
                {takenDown || elsewhere.length > 0 ? null : isBehind ? t("sent.newer") : t("sent.without", { title })}
              </span>
            </p>
            {isBehind && onUpdate !== null ? (
              <Button size="sm" onPress={() => onUpdate({ id, title: changesetTitle(changeset ?? layer, i18n) })} data-testid="sent-update">
                {t("sent.update")}
              </Button>
            ) : null}
            {goesOn ? (
              <Link to="/entries/$id" params={{ id: target.entry }} search={{ ...((elsewhere[0] ?? target.locale) ? { locale: elsewhere[0] ?? target.locale! } : {}), changeset: id, mode: "edit" }} className="button button-secondary button-sm" data-testid="sent-go-on">
                {t("sent.goOn")}
              </Link>
            ) : (
              <Link to="/changesets/$id" params={{ id }} search={{}} className="button button-secondary button-sm" data-testid="sent-see">
                {t(state === "in_review" && reviews ? "approval.review" : "sent.see")}
              </Link>
            )}
          </div>
        );
      })}
    </div>
  );
}
