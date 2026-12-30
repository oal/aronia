// What the review page offers for a changeset, from its state and review as the host reports them now (never from a
// cached "approved": an edit, a rebase or a schema rewrite drops an approval, so the page reads the changeset again).
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import type { I18n } from "../i18n/i18n.js";
import type { PlainKey } from "../i18n/types.js";

export type Review = NonNullable<AuthoringResult<"changesets.diff">["review"]>;

/** What can be done on the page now. */
export interface ReviewActions {
  canApprove: boolean;
  canReject: boolean;
  /** Why approving isn't offered (or what to know first), when it isn't. */
  why: PlainKey | null;
}

export function reviewActions(state: string | null | undefined, review: Review | null | undefined): ReviewActions {
  switch (state) {
    case "in_review":
      return { canApprove: true, canReject: true, why: null };
    case "approved":
      return review?.approved ? { canApprove: true, canReject: true, why: null } : { canApprove: true, canReject: true, why: "review.why.approvalMismatch" };
    case "open":
      return { canApprove: false, canReject: false, why: "review.why.open" };
    case "scheduled":
      return { canApprove: false, canReject: false, why: "review.why.scheduled" };
    case "published":
      return { canApprove: false, canReject: false, why: "review.why.published" };
    case "abandoned":
      return { canApprove: false, canReject: false, why: "review.why.abandoned" };
    default:
      return { canApprove: false, canReject: false, why: "review.why.other" };
  }
}

const STEP_KEYS: { readonly [kind: string]: PlainKey } = {
  requested: "step.requested",
  approved: "step.approved",
  rejected: "step.rejected",
  dropped: "step.dropped",
  voided: "step.voided",
};

/** A review step in words. */
export function stepLabel(kind: string, { t }: Pick<I18n, "t">): string {
  const key = STEP_KEYS[kind];
  return key ? t(key) : kind;
}

/** How someone stepped up, in words ("" for none). */
export function methodLabel(method: string | null | undefined, { t }: Pick<I18n, "t">): string {
  if (!method) return "";
  if (method === "passkey") return t("method.passkey");
  if (method === "local") return t("method.local");
  if (method.startsWith("oidc:")) return t("method.oidc", { provider: method.slice(5) });
  return method;
}

/** A connection's kind in words (CIMD, dynamic registration, or the aronia CLI's browser or device sign-in). */
export function connectionKindLabel(kind: string, { t }: Pick<I18n, "t">): string {
  switch (kind) {
    case "metadata":
      return t("connections.kind.metadata");
    case "dynamic":
      return t("connections.kind.dynamic");
    case "cli":
      return t("connections.kind.cli");
    default:
      return kind;
  }
}

/** The host part of a client id that is a URL (a metadata document), else null. */
export function clientHost(clientId: string): string | null {
  try {
    const url = new URL(clientId);
    return url.protocol === "https:" || url.protocol === "http:" ? url.host : null;
  } catch {
    return null;
  }
}

/** An actor as views carry it: its kind, id, the client it acted through, and its display name when Aronia knows one. */
export interface ActorLike {
  kind?: string;
  id: string;
  client?: string | null;
  name?: string | null;
}

/** The id of the local developer, the identity of development only (the core's `Actor.LocalDeveloperId`). */
export const LOCAL_DEVELOPER = "local-developer";

/**
 * The name of an actor Aronia itself defines, in the admin's language (the core names them in English): the local
 * developer, and Aronia itself (startup work, a scheduled publish without a person behind it).
 */
export function wellKnownName(actor: { id: string; kind?: string }, { t }: Pick<I18n, "t">): string | null {
  if (actor.id === LOCAL_DEVELOPER) return t("people.localDeveloper");
  if (actor.kind === "system" || actor.id === "system") return t("people.system");
  return null;
}

/**
 * An actor's name for people: a well-known actor's from the catalog, else their display name, a service by its client (its
 * id is an opaque `service:…`), else the id.
 */
export function actorName(actor: ActorLike, i18n: Pick<I18n, "t">): string {
  const known = wellKnownName(actor, i18n);
  if (known) return known;
  if (actor.name) return actor.name;
  if (actor.id.startsWith("service:") && actor.client) return actor.client;
  return actor.id;
}

/** Who sent the changeset back, with which comment: until it is asked about again. */
export function returnedOf(changeset: { state: string; review?: Pick<Review, "requested" | "rejected"> }): Review["rejected"] {
  const { requested, rejected } = changeset.review ?? {};
  return changeset.state === "open" && rejected && (!requested || rejected.at >= requested.at) ? rejected : null;
}

/** Whether somebody was asked about the changeset, so it is no longer only its writers': waiting, approved, sent back, scheduled or finished. */
export function wasSent(changeset: Parameters<typeof returnedOf>[0]): boolean {
  return changeset.state !== "open" || returnedOf(changeset) !== null;
}

/** Whether the changeset changes an entry. */
export function changesEntry(changeset: { entries: readonly { id: string }[] }, entry: string): boolean {
  return changeset.entries.some((e) => e.id === entry);
}

/** A changeset the person chose for the page they had open, and when approval of it had been asked for by then. */
export interface ChosenChangeset {
  changeset: string;
  entry: string | null;
  asked: string | null;
}

/**
 * Whether what is written on an entry may go into the changeset: nobody was asked about it, the entry is in it, or the
 * person chose it for this entry knowing of the last request.
 */
export function takesEntry(changeset: Parameters<typeof wasSent>[0] & { id: string; entries: readonly { id: string }[] }, entry: string | null, chosen: ChosenChangeset | null = null): boolean {
  if (!wasSent(changeset) || (entry !== null && changesEntry(changeset, entry))) return true;
  const asked = changeset.review?.requested?.at ?? null;
  return chosen !== null && chosen.asked !== null && asked !== null && entry !== null && chosen.entry === entry && sameId(chosen.changeset, changeset.id) && Date.parse(chosen.asked) === Date.parse(asked);
}

/** Whether two ids are the same: an address may have one in capitals. */
export function sameId(a: string | null, b: string | null): boolean {
  return a?.toLowerCase() === b?.toLowerCase();
}

/** What tells who an actor is. */
export interface ActorRef {
  id: string;
  client?: string | null | undefined;
}

/** Whether an actor acted through an agent or another app, not this admin (`useAdminClient`). */
export function throughAgent(actor: Pick<ActorRef, "client">, adminClient: string | null): boolean {
  return Boolean(actor.client) && actor.client !== adminClient;
}

/** Whether an actor is this person themselves, in the admin (`useIsMe`). */
export function isPerson(actor: ActorRef, person: string | null, adminClient: string | null): boolean {
  return person !== null && actor.id === person && !throughAgent(actor, adminClient);
}

/** An actor and the client it acted through, when that adds something: "Kari (Claude Code)". The admin's own doesn't. */
export function actorWithClient(actor: ActorLike, { t }: Pick<I18n, "t">, adminClient: string | null): string {
  const name = actorName(actor, { t });
  return throughAgent(actor, adminClient) && actor.client && actor.client !== name ? t("people.withClient", { who: name, client: actor.client }) : name;
}

/**
 * A changeset's name: its title, or for an agent's changeset (which has none) its client's and owner's, translated:
 * "Claude Code's changes for Kari Nordmann", once for a service acting for itself.
 */
export function changesetTitle(changeset: { title: string; kind: string; owner: ActorLike }, { t }: Pick<I18n, "t">): string {
  if (changeset.title.length > 0) return changeset.title;
  const owner = changeset.owner;
  const client = owner.client ?? t("people.someAgent");
  return owner.kind === "service" || owner.id.startsWith("service:") ? t("changeset.agentTitleOwn", { client }) : t("changeset.agentTitle", { client, who: actorName(owner, { t }) });
}

/**
 * An author in words: a person who wrote through an agent is marked; a service is the agent itself (its client), so it
 * is named as it is.
 */
export function authorText(author: ActorLike & { agent: boolean }, name: string, { t }: Pick<I18n, "t">): string {
  const service = author.kind === "service" || author.id.startsWith("service:");
  return author.agent && !service ? t("people.throughAgent", { who: name }) : name;
}

/** Who wrote to a changeset, in words: its authors by name (a person's writes through an agent marked), else its owner. */
export function authorsText(
  item: { owner: ActorLike; authors?: readonly (ActorLike & { agent: boolean })[] | null },
  i18n: Pick<I18n, "t" | "list">,
  adminClient: string | null,
): string {
  const authors = item.authors ?? [];
  if (authors.length === 0) return actorWithClient(item.owner, i18n, adminClient);
  // A service writing to its own changeset is named by its client (a service's id is an opaque `service:…`).
  const name = (a: ActorLike) => (a.id === item.owner.id && !a.name ? actorName({ ...a, client: a.client ?? item.owner.client ?? null }, i18n) : actorName(a, i18n));
  return i18n.list(authors.map((a) => authorText(a, name(a), i18n)));
}

/** The states in which a changeset still takes edits (its entries, title and description). */
export const WRITABLE_STATES: readonly string[] = ["open", "in_review", "approved"];

/** What a changeset's page offers for a changeset in a state, given what the actor may run (access.mine). */
export interface ChangesetOffers {
  edit: boolean;
  workIn: boolean;
  addEntry: boolean;
  removeEntry: boolean;
  /** One entry out of a scheduled changeset: off the schedule, out, and scheduled again. */
  takeOut: boolean;
  requestReview: boolean;
  schedule: boolean;
  unschedule: boolean;
  publish: boolean;
  abandon: boolean;
}

/**
 * The page's actions for a state: hints from access.mine and the lifecycle (docs/spec/03-content-model.md#changeset-lifecycle),
 * never rules; the core answers every call, and a refusal shows as it comes. `mayRename` is the core's answer for
 * changesets.update to a limited grant, when the changeset gives one (null or absent: access.mine decides).
 */
export function changesetOffers(state: string | null | undefined, may: (operation: string) => boolean, mayRename?: boolean | null): ChangesetOffers {
  const writable = state !== null && state !== undefined && WRITABLE_STATES.includes(state);
  return {
    edit: writable && (mayRename ?? may("changesets.update")),
    workIn: writable && may("entries.update"),
    addEntry: writable && may("changesets.addEntry"),
    removeEntry: writable && may("changesets.removeEntry"),
    takeOut: state === "scheduled" && ["changesets.unschedule", "changesets.removeEntry", "changesets.schedule"].every(may),
    requestReview: state === "open" && may("changesets.requestReview"),
    schedule: writable && may("changesets.schedule"),
    unschedule: (state === "scheduled" || state === "failed") && may("changesets.unschedule"),
    publish: writable && may("changesets.publish"),
    abandon: writable && may("changesets.abandon"),
  };
}

/** What a person can do with a changeset under review: the bar has one of these as its main action, and may have one beside it. */
export type ReviewStep = "publish" | "schedule" | "unschedule" | "requestReview" | "approve" | "reject" | "addEntry" | "fix";

/** What the bar leads with. `says`: why there is nothing to press (or where the changeset is). */
export interface ReviewMain {
  main: ReviewStep | null;
  beside: ReviewStep | null;
  says: PlainKey | null;
}

export interface ReviewMainInput {
  state: string | null | undefined;
  /** The approval it has holds for its content as it is. */
  approved: boolean;
  entries: number;
  offers: ChangesetOffers;
  canApprove: boolean;
  canReject: boolean;
  /** The core's validation found something, or a field has a conflict. */
  stopped: boolean;
}

/**
 * The action that fits the changeset's state and the person. A hint, as `changesetOffers` is: the core answers every call.
 * Whether publishing needs an approval is known only to a dry run, which the publish dialog makes when the person goes for it.
 */
export function reviewMain({ state, approved, entries, offers, canApprove, canReject, stopped }: ReviewMainInput): ReviewMain {
  const only = (says: PlainKey, beside: ReviewStep | null = null): ReviewMain => ({ main: null, beside, says });
  const does = (main: ReviewStep, beside: ReviewStep | null = null): ReviewMain => ({ main, beside, says: null });
  if (state === "published") return only("state.published");
  if (state === "abandoned") return only("state.abandoned");
  if (state === "scheduled") return only("state.scheduled", offers.unschedule ? "unschedule" : null);
  if (state === "failed") return offers.unschedule ? does("unschedule") : only("state.failed");
  if (state === "publishing") return only("state.publishing");
  if (entries === 0) return offers.addEntry ? does("addEntry") : only("review.bar.empty");
  if (canApprove && !approved) return does("approve", canReject ? "reject" : null);
  if (stopped) return does("fix");
  // Someone asked for an approval and it isn't there: that is what it waits for, whoever may publish.
  if (state === "in_review") return only("review.bar.waiting", offers.publish ? "publish" : null);
  if (offers.publish) return does("publish", approved ? (offers.schedule ? "schedule" : null) : offers.requestReview ? "requestReview" : null);
  if (offers.requestReview) return does("requestReview");
  return only(approved ? "state.approved" : state === "open" ? "review.bar.open" : "review.bar.waiting");
}
