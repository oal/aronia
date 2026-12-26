// The entry's history (docs/spec/13-admin.md#saving): its versions and checkpoints (entries.versions, with who made each
// and why), what happened to it (entries.events), a diff between any two states (entries.diff, shown with the review
// page's field diffs, rich text rendered) and Restore (entries.restoreVersion into the form's layer, after a dry run
// that shows what it changes). A restore is a write like any other: what was typed goes first, and after it the form
// reads the draft again, so nothing typed meanwhile is written over unseen.
import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useEffect, useMemo, useRef, useState } from "react";
import { Dialog, Heading, Modal, ModalOverlay, Tab, TabList, TabPanel, Tabs } from "react-aria-components";
import { isAroniaError, type JsonValue } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { mayRun, throughAgent, useAccess, useAdminClient, useApp } from "../app.js";
import { FieldChanges, fieldNameOf } from "../components/FieldDiff.js";
import { Icon } from "../components/icons.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { useReferenceTitles } from "../components/useTitles.js";
import { Badge, Button, RelativeTime, SelectField } from "../components/ui.js";
import { useI18n, type I18n } from "../i18n/i18n.js";
import type { PlainKey } from "../i18n/types.js";
import { actorName } from "../model/review.js";
import { groupChanges, humanizeKey } from "../model/diff.js";
import { readForm, type FormModel } from "../model/form.js";
import type { EditorSession, EditorTarget } from "./session.js";

type Version = AuthoringResult<"entries.versions">["items"][number];
type Event = AuthoringResult<"entries.events">["items"][number];
type Change = AuthoringResult<"entries.diff">["parts"][number]["changes"][number];

const DRAFT = "draft";
const PUBLISHED = "published";

const REASONS: { readonly [reason: string]: PlainKey } = {
  save: "history.reason.save",
  autosave: "history.reason.autosave",
  review: "history.reason.review",
  discard: "history.reason.discard",
};

const EVENTS: { readonly [type: string]: PlainKey } = {
  "entry.created": "history.event.created",
  "entry.draftSaved": "history.event.draftSaved",
  "entry.variantCreated": "history.event.variantCreated",
  "entry.published": "history.event.published",
  "entry.unpublished": "history.event.unpublished",
  "entry.deleted": "history.event.deleted",
  "entry.restored": "history.event.restored",
  "entry.draftRebased": "history.event.draftRebased",
  "entry.moved": "history.event.moved",
  "entry.checkpointSaved": "history.event.checkpointSaved",
  "entry.draftDiscarded": "history.event.draftDiscarded",
  "draft.leaseTakenOver": "history.event.leaseTakenOver",
  "changeset.entryAdded": "history.event.entryAdded",
  "changeset.entryRemoved": "history.event.entryRemoved",
  "changeset.changeAdded": "history.event.changeAdded",
  "changeset.published": "history.event.changesetPublished",
};

/** A version in words: "Published", "Saved version", "Autosave", … */
export function versionKind(v: Pick<Version, "kind" | "reason">, { t }: Pick<I18n, "t">): string {
  if (v.kind === "published") return t("history.kind.published");
  const key = v.reason ? REASONS[v.reason] : undefined;
  return key ? t(key) : t("history.kind.checkpoint");
}

function actorText(actor: { id: string; name: string | null; client: string | null; kind: string }, t: I18n["t"], adminClient: string | null): string {
  const who = actorName(actor, { t });
  return actor.kind === "user" && throughAgent(actor, adminClient) ? t("people.throughAgent", { who }) : who;
}

/** One state's label in the compare selects. */
function stateLabel(state: string, versions: readonly Version[], i18n: I18n): string {
  const { t } = i18n;
  if (state === DRAFT) return t("history.state.draft");
  if (state === PUBLISHED) return t("history.state.published");
  const v = versions.find((x) => x.id === state);
  if (!v) return t("history.state.version");
  return t("history.state.versionOf", { kind: versionKind(v, i18n), number: v.number, part: v.locale ? i18n.languageName(v.locale) : t("history.sharedFields"), when: i18n.dateTime(v.createdAt) });
}

export function HistoryDrawer({
  isOpen,
  onOpenChange,
  target,
  entryType,
  session,
  readOnly,
  onRestored,
  onReread,
}: {
  isOpen: boolean;
  onOpenChange: (open: boolean) => void;
  target: EditorTarget;
  /** The entry's type: the activity tab names changed fields by its labels. */
  entryType: string;
  session: EditorSession;
  readOnly: boolean;
  onRestored: (version: Version) => void;
  onReread: () => void;
}) {
  const { t } = useI18n();
  return (
    <ModalOverlay className="modal-overlay drawer-overlay" isOpen={isOpen} onOpenChange={onOpenChange} isDismissable>
      <Modal className="drawer">
        <Dialog className="drawer-dialog" data-testid="history">
          {({ close }) => (
            <>
              <header className="drawer-header">
                <Heading slot="title" className="dialog-title">
                  {t("history.title")}
                </Heading>
                <Button variant="quiet" size="sm" icon="close" aria-label={t("history.close")} onPress={close} />
              </header>
              <HistoryBody target={target} entryType={entryType} session={session} readOnly={readOnly} onRestored={onRestored} onReread={onReread} />
            </>
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

function HistoryBody({
  target,
  entryType,
  session,
  readOnly,
  onRestored,
  onReread,
}: {
  target: EditorTarget;
  entryType: string;
  session: EditorSession;
  readOnly: boolean;
  onRestored: (version: Version) => void;
  onReread: () => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const adminClient = useAdminClient();
  // An entry created in the changeset exists only in its layer, so entries.versions asked by id answers not_found.
  // Only then is it asked again with the form's changeset, which also filters the list to that changeset's
  // checkpoints; an entry that exists outside the changeset (including one created in a now published changeset) is
  // answered by the first call. Both questions run in one query, so no error shows in between. The layer that
  // answered the first page is remembered for the following pages only: the first page, read again (the window coming
  // back), asks by id first, so a changeset published while the drawer is open is seen at once.
  const layer = useRef<{ key: string; changeset: string | null } | null>(null);
  const layerKey = `${target.entry}|${target.changeset ?? ""}|${session.sys.revision}`;
  const readVersions = (changeset: string | null, cursor: string | null) =>
    api.call("entries.versions", { entry: target.entry, limit: 20, ...(changeset ? { changeset } : {}), ...(cursor ? { cursor } : {}) });
  const versions = useInfiniteQuery({
    queryKey: ["history", target.entry, "versions", target.changeset, session.sys.revision],
    queryFn: async ({ pageParam }) => {
      const answered = pageParam !== null && layer.current?.key === layerKey ? layer.current.changeset : undefined;
      if (answered !== undefined) return readVersions(answered, pageParam);
      try {
        const page = await readVersions(null, pageParam);
        layer.current = { key: layerKey, changeset: null };
        return page;
      } catch (error) {
        if (target.changeset === null || !isAroniaError(error, "not_found")) throw error;
        const page = await readVersions(target.changeset, pageParam);
        layer.current = { key: layerKey, changeset: target.changeset };
        return page;
      }
    },
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.next ?? null,
  });
  // The parts this form edits: the invariant part and its locale's variant.
  const items = useMemo(
    () => (versions.data?.pages.flatMap((p) => p.items) ?? []).filter((v) => v.locale === null || target.locale === null || v.locale === target.locale),
    [versions.data, target.locale],
  );
  const [from, setFrom] = useState<string>(PUBLISHED);
  const [to, setTo] = useState<string>(DRAFT);
  const [restoring, setRestoring] = useState<Version | null>(null);
  const canRestore = !readOnly && mayRun(access.data, "entries.restoreVersion");
  // Two versions compare only within one part (the core says so): beside a version, the other side offers that part's.
  const optionsBeside = (other: string) => {
    const part = items.find((v) => v.id === other);
    const versions = part ? items.filter((v) => v.locale === part.locale) : items;
    return [DRAFT, PUBLISHED, ...versions.map((v) => v.id)].map((id) => ({ id, label: stateLabel(id, items, i18n) }));
  };
  return (
    <>
    <Tabs className="drawer-tabs">
      <TabList className="tabs tab-list" aria-label={t("history.title")}>
        <Tab id="versions" className="tab">
          {t("history.versions")}
        </Tab>
        <Tab id="activity" className="tab">
          {t("history.activity")}
        </Tab>
      </TabList>
      <TabPanel id="versions" className="tab-panel">
        <section className="history-compare" aria-labelledby="history-compare-title">
          <h3 id="history-compare-title" className="history-heading">
            {t("history.compare")}
          </h3>
          <div className="history-compare-pick">
            <SelectField label={t("history.from")} value={from} onChange={setFrom} options={optionsBeside(to)} />
            <SelectField label={t("history.to")} value={to} onChange={setTo} options={optionsBeside(from)} />
          </div>
          <DiffView target={target} from={from} to={to} revision={session.sys.revision} />
        </section>
        <section aria-labelledby="history-versions-title">
          <h3 id="history-versions-title" className="history-heading">
            {t("history.versionsTitle")}
          </h3>
          {versions.isPending ? <Loading label={t("common.loading")} /> : null}
          {versions.isError ? <ProblemNotice error={versions.error} /> : null}
          {versions.isSuccess && items.length === 0 ? <p className="muted">{t("history.noVersions")}</p> : null}
          <ol className="history-list" data-testid="history-versions">
            {items.map((v) => (
              <li key={v.id} className="history-item" data-kind={v.kind} data-reason={v.reason ?? undefined}>
                <div className="history-item-main">
                  <p className="history-item-title">
                    <Badge tone={v.kind === "published" ? "success" : "neutral"}>{versionKind(v, i18n)}</Badge>
                    <span className="muted">#{v.number}</span>
                    <span className="chip">{v.locale ? i18n.languageName(v.locale) : t("history.sharedFields")}</span>
                    {v.current ? <Badge tone="accent">{t("history.live")}</Badge> : null}
                  </p>
                  <p className="history-item-meta">
                    {actorText(v.actor, t, adminClient)} · <RelativeTime value={v.createdAt} />
                    {v.changeset ? (
                      <>
                        {" · "}
                        <Link to="/changesets/$id" params={{ id: v.changeset }} className="text-link">
                          {t("history.inChangeset")}
                        </Link>
                      </>
                    ) : null}
                  </p>
                  {v.note ? <p className="history-note">“{v.note}”</p> : null}
                </div>
                <div className="buttons">
                  <Button
                    size="sm"
                    variant="quiet"
                    onPress={() => {
                      setFrom(v.id);
                      setTo(DRAFT);
                      document.getElementById("history-compare-title")?.scrollIntoView({ block: "start" });
                    }}
                  >
                    {t("history.compareWithDraft")}
                  </Button>
                  {canRestore ? (
                    <Button size="sm" onPress={() => setRestoring(v)}>
                      {t("history.restore")}
                    </Button>
                  ) : null}
                </div>
              </li>
            ))}
          </ol>
          {versions.hasNextPage ? (
            <Button size="sm" onPress={() => void versions.fetchNextPage()} isDisabled={versions.isFetchingNextPage}>
              {t("changesets.more")}
            </Button>
          ) : null}
        </section>
      </TabPanel>
      <TabPanel id="activity" className="tab-panel">
        <EventList target={target} entryType={entryType} revision={session.sys.revision} />
      </TabPanel>
    </Tabs>
    {/* Outside the tabs: their collection renders its children more than once. */}
    <RestoreDialog
      version={restoring}
      onClose={() => setRestoring(null)}
      target={target}
      session={session}
      onRestored={(v) => {
        setFrom(v.id);
        setTo(DRAFT);
        onRestored(v);
      }}
      onReread={onReread}
    />
    </>
  );
}

function useDiffModel(): FormModel {
  const { api } = useApp();
  const { lang } = useI18n();
  const schema = useQuery({ queryKey: ["schema"], queryFn: () => api.call("schema.get"), staleTime: 5 * 60_000 });
  return useMemo(() => readForm(schema.data?.manifest, lang), [schema.data, lang]);
}

/** Field changes as the review page shows them, one block per part. */
export function ChangesView({ type, parts, changeset, level = 4 }: { type: string; changeset: string | null; parts: readonly { locale: string | null; changes: readonly Change[] }[]; level?: 3 | 4 }) {
  const i18n = useI18n();
  const { t } = i18n;
  const model = useDiffModel();
  const values = useMemo(() => parts.flatMap((p) => p.changes.flatMap((c): JsonValue[] => [c.before, c.after])), [parts]);
  const titles = useReferenceTitles(values, changeset);
  const Head = level === 3 ? "h3" : "h4";
  return (
    <div className="changes-view">
      {parts.map((part) => (
        <div className="part" key={part.locale ?? "invariant"}>
          <Head className="part-head">{part.locale ? t("review.part.locale", { locale: i18n.languageName(part.locale) }) : t("review.part.invariant")}</Head>
          {part.changes.length === 0 ? <p className="muted">{t("history.noDifferences")}</p> : null}
          {groupChanges(part.changes).map((group) => (
            <FieldChanges key={group.field} group={group} type={type} model={model} titles={titles} />
          ))}
        </div>
      ))}
    </div>
  );
}

function DiffView({ target, from, to, revision }: { target: EditorTarget; from: string; to: string; revision: number }) {
  const { t } = useI18n();
  const { api } = useApp();
  const diff = useQuery({
    queryKey: ["history", target.entry, "diff", from, to, target.locale, target.changeset, revision],
    enabled: from !== to,
    queryFn: () => api.call("entries.diff", { entry: target.entry, from, to, ...(target.locale ? { locale: target.locale } : {}), ...(target.changeset ? { changeset: target.changeset } : {}) }),
  });
  if (from === to) return <p className="muted">{t("history.sameState")}</p>;
  if (diff.isPending) return <Loading label={t("common.loading")} />;
  if (diff.isError) return <ProblemNotice error={diff.error} />;
  return (
    <div data-testid="history-diff">
      <ChangesView type={diff.data.type} changeset={target.changeset} parts={diff.data.parts} />
    </div>
  );
}

function EventList({ target, entryType, revision }: { target: EditorTarget; entryType: string; revision: number }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const events = useInfiniteQuery({
    queryKey: ["history", target.entry, "events", revision],
    queryFn: ({ pageParam }) => api.call("entries.events", { entry: target.entry, limit: 20, ...(pageParam ? { cursor: pageParam } : {}) }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.next ?? null,
  });
  const items = events.data?.pages.flatMap((p) => p.items) ?? [];
  return (
    <section aria-labelledby="history-activity-title">
      <h3 id="history-activity-title" className="history-heading">
        {t("history.activityTitle")}
      </h3>
      {events.isPending ? <Loading label={t("common.loading")} /> : null}
      {events.isError ? <ProblemNotice error={events.error} /> : null}
      {events.isSuccess && items.length === 0 ? <p className="muted">{t("history.noEvents")}</p> : null}
      <ol className="history-list" data-testid="history-events">
        {items.map((e) => (
          <EventRow key={e.id} event={e} entryType={entryType} />
        ))}
      </ol>
      {events.hasNextPage ? (
        <Button size="sm" onPress={() => void events.fetchNextPage()} isDisabled={events.isFetchingNextPage}>
          {t("changesets.more")}
        </Button>
      ) : null}
    </section>
  );
}

function EventRow({ event, entryType }: { event: Event; entryType: string }) {
  const i18n = useI18n();
  const model = useDiffModel();
  const { t } = i18n;
  const adminClient = useAdminClient();
  const key = EVENTS[event.type];
  const locale = typeof event.payload["locale"] === "string" ? event.payload["locale"] : null;
  const fields = Array.isArray(event.payload["fields"]) ? event.payload["fields"].filter((f): f is string => typeof f === "string") : [];
  return (
    <li className="history-item" data-type={event.type}>
      <div className="history-item-main">
        <p className="history-item-title">
          <Icon name={event.type.startsWith("changeset.") ? "changesets" : event.type === "entry.published" ? "check" : "pencil"} />
          <span>{key ? t(key) : humanizeKey(event.type.replace(/^[a-z]+\./, ""))}</span>
          {locale ? <span className="chip">{i18n.languageName(locale)}</span> : null}
        </p>
        <p className="history-item-meta">
          {actorText(event.actor, t, adminClient)} · <RelativeTime value={event.at} />
          {event.changeset ? (
            <>
              {" · "}
              <Link to="/changesets/$id" params={{ id: event.changeset }} className="text-link">
                {t("history.inChangeset")}
              </Link>
            </>
          ) : null}
        </p>
        {fields.length > 0 ? <p className="history-note">{i18n.list(fields.map((f) => fieldNameOf(model, entryType, f, t)))}</p> : null}
      </div>
    </li>
  );
}

/**
 * Restore: a dry run first shows what the version's values change in the form's layer; confirming writes them (with
 * the confirm token when the operation asked for one), and the form reads the draft again.
 */
function RestoreDialog({
  version,
  onClose,
  target,
  session,
  onRestored,
  onReread,
}: {
  version: Version | null;
  onClose: () => void;
  target: EditorTarget;
  session: EditorSession;
  onRestored: (version: Version) => void;
  onReread: () => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const adminClient = useAdminClient();
  type Dry = AuthoringResult<"entries.restoreVersion">;
  const [dry, setDry] = useState<{ result: Dry; token: string | null } | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const layer = target.changeset ? { changeset: target.changeset } : { target: "shared" };
  useEffect(() => {
    if (!version) return;
    let live = true;
    setDry(null);
    setError(null);
    let token: string | null = null;
    void session
      .flush()
      .then(() =>
        api.call("entries.restoreVersion", { entry: target.entry, version: version.id, ...layer, baseRevision: session.buffer.revision }, { dryRun: true, onConfirmToken: (tk) => (token = tk) }),
      )
      .then((result) => {
        if (live) setDry({ result, token });
      })
      .catch((err: unknown) => {
        if (live) setError(err);
      });
    return () => {
      live = false;
    };
    // The dry run is for this version, as the draft is when the dialog opens.
  }, [version]);
  const restore = (close: () => void) => {
    if (!version || !dry) return;
    setBusy(true);
    setError(null);
    session
      .serverWrite((baseRevision) =>
        api.call("entries.restoreVersion", { entry: target.entry, version: version.id, ...layer, baseRevision }, dry.token ? { confirmToken: dry.token } : {}),
      )
      .then(() => {
        close();
        onRestored(version);
      })
      .catch((err: unknown) => {
        setError(err);
        onReread();
      })
      .finally(() => setBusy(false));
  };
  const changes = dry?.result.changes ?? [];
  return (
    <ModalOverlay className="modal-overlay" isOpen={version !== null} onOpenChange={(open) => (open ? undefined : onClose())} isDismissable>
      <Modal className="modal modal-wide">
        <Dialog role="alertdialog" className="dialog" data-testid="restore-dialog">
          {({ close }) => (
            <>
              <Heading slot="title" className="dialog-title">
                {version ? t("history.restoreTitle", { kind: versionKind(version, i18n), number: version.number }) : ""}
              </Heading>
              <div className="dialog-body">
                <p>{target.changeset ? t("history.restoreTextChangeset") : t("history.restoreText")}</p>
                {version ? (
                  <p className="muted">
                    {actorText(version.actor, t, adminClient)} · {i18n.dateTime(version.createdAt)}
                  </p>
                ) : null}
                {!dry && !error ? <Loading label={t("history.restoreChecking")} /> : null}
                {dry && dry.result.unchanged ? <p data-testid="restore-unchanged">{t("history.restoreUnchanged")}</p> : null}
                {dry && !dry.result.unchanged ? (
                  // Scrolls when long: focusable, so a keyboard can scroll it.
                  <div className="restore-changes" data-testid="restore-changes" tabIndex={0} role="region" aria-labelledby="restore-changes-title">
                    <p className="field-label" id="restore-changes-title">
                      {t("history.restoreChanges", { count: new Set(changes.map((c) => c.path.split(/[.[#]/)[0])).size })}
                    </p>
                    <ChangesView type={dry.result.entry.type} changeset={target.changeset} parts={[{ locale: version?.locale ?? null, changes }]} level={3} />
                  </div>
                ) : null}
                {error ? <ProblemNotice error={error} /> : null}
              </div>
              <div className="dialog-actions">
                <Button onPress={close}>{t("common.cancel")}</Button>
                <Button variant="primary" isDisabled={busy || !dry || dry.result.unchanged} onPress={() => restore(close)}>
                  {t("history.restoreConfirm")}
                </Button>
              </div>
            </>
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
