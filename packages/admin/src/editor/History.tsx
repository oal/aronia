// The entry's history (docs/spec/13-admin.md#saving): its versions and saved drafts (entries.versions, a row for what was
// saved or published together, with who, why and what it changed), and what happened to it (entries.events). A version pressed goes on the stage (versions/EarlierVersion.tsx), and
// under it stands what differs from the draft, each field with Bring back.
import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useMemo, useRef } from "react";
import { Tab, TabList, TabPanel, Tabs } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { throughAgent, useAdminClient, useApp } from "../app.js";
import { fieldNameOf } from "../components/FieldDiff.js";
import { Icon } from "../components/icons.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { Badge, Button, RelativeTime } from "../components/ui.js";
import { useI18n, type I18n } from "../i18n/i18n.js";
import type { PlainKey } from "../i18n/types.js";
import { humanizeKey } from "../model/diff.js";
import type { FormModel } from "../model/form.js";
import { actorName, changesetTitle } from "../model/review.js";
import type { EditorSession, EditorTarget } from "./session.js";
import { VersionMark } from "./versions/EarlierVersion.js";
import { versionKind } from "./versions/kind.js";
import { changedText, isLive } from "./versions/parts.js";
import type { Earlier } from "./versions/useEarlier.js";

type Event = AuthoringResult<"entries.events">["items"][number];

const EVENTS: { readonly [type: string]: PlainKey } = {
  "entry.created": "history.event.created",
  "entry.draftSaved": "history.event.draftSaved",
  "entry.variantCreated": "history.event.variantCreated",
  "entry.published": "history.event.published",
  "entry.unpublished": "history.event.unpublished",
  "entry.publishUntilChanged": "history.event.publishUntilChanged",
  "entry.publishUntilFailed": "history.event.publishUntilFailed",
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

function actorText(actor: { id: string; name: string | null; client: string | null; kind: string }, t: I18n["t"], adminClient: string | null): string {
  const who = actorName(actor, { t });
  return actor.kind === "user" && throughAgent(actor, adminClient) ? t("people.throughAgent", { who }) : who;
}

/** The core's note on the version it saves as an entry's edits move into a changeset or out of one, which names it by its id. */
const MOVE_NOTE = /^Moved (into|out of) the changeset ([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})$/i;

export function moveNote(note: string): { into: boolean; changeset: string } | null {
  const found = MOVE_NOTE.exec(note);
  return found ? { into: found[1]!.toLowerCase() === "into", changeset: found[2]! } : null;
}

/** A changeset by its title, as a link; "a changeset" while that is read, and where the person can't read it. */
function ChangesetName({ id }: { id: string }) {
  const i18n = useI18n();
  const { api } = useApp();
  const { data } = useQuery({ queryKey: ["changeset", id, "get"], queryFn: () => api.call("changesets.get", { changeset: id }), staleTime: 60_000, retry: false });
  return data === undefined ? (
    i18n.t("history.aChangeset")
  ) : (
    <Link to="/changesets/$id" params={{ id }} className="text-link" data-testid="history-changeset">
      {changesetTitle(data, i18n)}
    </Link>
  );
}

/** The changeset a version belongs to, or its edits moved into or out of then. */
function InChangeset({ version }: { version: { changeset?: string | null; note?: string | null } }) {
  const { rich } = useI18n();
  const moved = version.note ? moveNote(version.note) : null;
  const id = moved?.changeset ?? version.changeset ?? null;
  if (id === null) return null;
  return <p className="history-changeset">{rich(moved === null ? "history.in" : moved.into ? "history.movedInto" : "history.movedOutOf", { changeset: <ChangesetName id={id} /> })}</p>;
}

/** The drawer's History tab: the entry's versions and what happened to it. */
export function HistoryPanel({
  target,
  entryType,
  model,
  session,
  earlier,
  onChoose,
}: {
  target: EditorTarget;
  entryType: string;
  model: FormModel;
  session: EditorSession;
  /** The version on the stage, and what it does. */
  earlier: Earlier;
  onChoose: Earlier["choose"];
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const adminClient = useAdminClient();
  // An entry created in the changeset exists only in its layer, so entries.versions asked by id answers not_found.
  // Only then is it asked again with the form's changeset, which also filters the list to that changeset's
  // checkpoints; an entry that exists outside the changeset (including one created in a now published changeset) is
  // answered by the first call. Both questions run in one query, so no error shows in between. The layer that
  // answered the first page is remembered for the following pages only: the first page, read again (the window coming
  // back), asks by id first, so a changeset published while the drawer is open is seen at once.
  const layer = useRef<{ key: string; changeset: string | null } | null>(null);
  const layerKey = `${target.entry}|${target.locale ?? ""}|${target.changeset ?? ""}|${session.sys.revision}`;
  const readVersions = (changeset: string | null, cursor: string | null) =>
    api.call("entries.versions", { entry: target.entry, together: true, ...(target.locale === null ? {} : { locale: target.locale }), limit: 20, ...(changeset ? { changeset } : {}), ...(cursor ? { cursor } : {}) });
  const versions = useInfiniteQuery({
    queryKey: ["history", target.entry, "versions", target.locale, target.changeset, session.sys.revision],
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
  const items = useMemo(() => versions.data?.pages.flatMap((p) => p.items) ?? [], [versions.data]);
  return (
    <Tabs className="drawer-tabs" data-testid="history">
      <TabList className="tabs tab-list" aria-label={t("history.title")}>
        <Tab id="versions" className="tab">
          {t("history.versions")}
        </Tab>
        <Tab id="activity" className="tab">
          {t("history.activity")}
        </Tab>
      </TabList>
      <TabPanel id="versions" className="tab-panel">
        <section aria-label={t("history.versions")}>
          <p className="history-intro">{t("version.intro")}</p>
          {versions.isPending ? <Loading label={t("common.loading")} /> : null}
          {versions.isError ? <ProblemNotice error={versions.error} /> : null}
          {versions.isSuccess && items.length === 0 ? <p className="muted">{t("history.noVersions")}</p> : null}
          <ol className="history-list" data-testid="history-versions">
            {items.map((v) => {
              const shown = earlier.version?.id === v.id;
              const changed = changedText(v, model, entryType, i18n);
              return (
                <li key={v.id} className="history-item" data-kind={v.kind} data-reason={v.reason ?? undefined} data-shown={shown ? "true" : undefined}>
                  <button type="button" className="history-pick" aria-current={shown ? "true" : undefined} onClick={() => (shown ? earlier.close() : onChoose(v, items))} data-version={v.id} data-testid="history-pick">
                    <VersionMark version={v} />
                    <span className="history-item-main">
                      <span className="history-item-title">{i18n.dateTime(v.createdAt)}</span>
                      <span className="history-item-meta">
                        {versionKind(v, i18n)}, {actorText(v.actor, t, adminClient)}
                      </span>
                      {changed === null ? null : <span className="history-item-meta">{changed}</span>}
                      {v.note && moveNote(v.note) === null ? <span className="history-note">“{v.note}”</span> : null}
                    </span>
                    {isLive(v) ? <Badge tone="accent">{t("history.live")}</Badge> : null}
                  </button>
                  <InChangeset version={v} />
                  {shown ? <Differs earlier={earlier} /> : null}
                </li>
              );
            })}
          </ol>
          {versions.hasNextPage ? (
            <Button size="sm" onPress={() => void versions.fetchNextPage()} isDisabled={versions.isFetchingNextPage}>
              {t("changesets.more")}
            </Button>
          ) : null}
        </section>
      </TabPanel>
      <TabPanel id="activity" className="tab-panel">
        <EventList target={target} entryType={entryType} model={model} revision={session.sys.revision} />
      </TabPanel>
    </Tabs>
  );
}

/** What differs between the draft and the version on the stage: each field goes to its change, and can be brought back alone. */
function Differs({ earlier }: { earlier: Earlier }) {
  const { t } = useI18n();
  const { differences, fields, steps } = earlier;
  const current = steps.current?.key;
  return (
    <div className="history-differs" data-testid="history-differs">
      {differences === null ? (
        earlier.error !== null ? (
          <ProblemNotice error={earlier.error} />
        ) : (
          <Loading label={t("common.loading")} />
        )
      ) : fields.length === 0 ? (
        <p className="muted">{t("version.same")}</p>
      ) : (
        <>
          <p className="history-differs-title">{t("version.differs")}</p>
          <ul aria-label={t("version.differs")}>
            {fields.map((f) => (
              <li key={f.field} className="history-differs-field">
                <button type="button" className="review-change" aria-current={current !== undefined && f.keys.includes(current) ? "true" : undefined} onClick={() => steps.go(f.keys[0]!)}>
                  <span className="review-change-name">{f.label}</span>
                  {f.shared ? <span className="history-shared">{t("form.shared")}</span> : null}
                </button>
                {earlier.mayBringBack ? (
                  <Button size="sm" isDisabled={earlier.busy} aria-label={t("version.bringBackField", { field: f.label })} onPress={() => earlier.bringBackField(f.field)} data-testid="history-bring-back">
                    {t("version.bringBack")}
                  </Button>
                ) : null}
              </li>
            ))}
          </ul>
        </>
      )}
    </div>
  );
}

function EventList({ target, entryType, model, revision }: { target: EditorTarget; entryType: string; model: FormModel; revision: number }) {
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
          <EventRow key={e.id} event={e} entryType={entryType} model={model} />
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

function EventRow({ event, entryType, model }: { event: Event; entryType: string; model: FormModel }) {
  const i18n = useI18n();
  const { t, rich } = i18n;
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
              {rich("history.in", { changeset: <ChangesetName id={event.changeset} /> })}
            </>
          ) : null}
        </p>
        {fields.length > 0 ? <p className="history-note">{i18n.list(fields.map((f) => fieldNameOf(model, entryType, f, t)))}</p> : null}
      </div>
    </li>
  );
}
