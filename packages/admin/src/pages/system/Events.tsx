// System › Events (docs/spec/13-admin.md#system): the event log, newest first, a page at a time, with filters kept in
// the address (`/admin/system/events?type=entry.*&actor=me`). The type picker comes from events.types, actors are named
// with their client, entries and changesets link by their short id, and a payload opens on demand.
import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useEffect, useState } from "react";
import { Button as AriaButton } from "react-aria-components";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useAccess, useAdminClient, useApp } from "../../app.js";
import { Icon } from "../../components/icons.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Badge, Button, EmptyState, RelativeTime, SelectField, TextInputField, type Option } from "../../components/ui.js";
import { useDocumentTitle, useI18n, type I18n } from "../../i18n/i18n.js";
import type { MessageKey, PlainKey } from "../../i18n/types.js";
import { actorWithClient } from "../../model/review.js";
import { EVENT_FILTER_KEYS as FILTER_KEYS, eventsInput, type EventFilters } from "./eventFilters.js";
import { NoTabAccess } from "./System.js";
import { groupEvents, type EventType } from "./Webhooks.js";

export type { EventFilters } from "./eventFilters.js";

export type Event = AuthoringResult<"events.list">["items"][number];

const PAGE_SIZE = 20;

/** The type picker's options: every type, then for each group its prefix(s) and each event type with its label, then a current type the host doesn't know by its own name. */
export function eventTypeOptions(types: readonly EventType[], current: string | undefined, i18n: Pick<I18n, "t" | "lang">): Option<string>[] {
  const options: Option<string>[] = [{ id: "any", label: i18n.t("events.filter.anyType") }];
  for (const group of groupEvents(types)) {
    const prefixes = [...new Set(group.items.map((e) => `${e.name.split(".")[0] ?? ""}.*`))];
    for (const prefix of prefixes) {
      options.push({ id: prefix, label: i18n.t("events.filter.prefix", { group: i18n.t(group.label), pattern: prefix }) });
    }
    for (const type of group.items) {
      options.push({ id: type.name, label: type.label[i18n.lang === "nb" ? "nb" : "en"] || type.name });
    }
  }
  if (current && current !== "any" && !options.some((option) => option.id === current)) {
    const known = types.find((e) => e.name === current);
    options.push({ id: current, label: known ? known.label[i18n.lang === "nb" ? "nb" : "en"] || known.name : current });
  }
  return options;
}

/** The label of an event type, or its name when the host doesn't know it. */
function typeLabel(type: string, types: ReadonlyMap<string, EventType>, lang: I18n["lang"]): string {
  const known = types.get(type);
  return known ? known.label[lang === "nb" ? "nb" : "en"] : type;
}

const RETENTION_KEYS: { readonly [retention: string]: PlainKey } = {
  draft: "events.retention.draft",
  audit: "events.retention.audit",
};

/** A short id as the admin links to entries and changesets without asking for each one's title: UUIDv7's last characters are the distinct ones. */
export function shortId(id: string): string {
  return id.slice(-8);
}

export function EventsPage({ filters }: { filters: EventFilters }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const navigate = useNavigate();
  useDocumentTitle(t("system.tab.events"));
  const [draft, setDraft] = useState<EventFilters>(filters);
  useEffect(() => setDraft(filters), [filters.type, filters.actor, filters.client, filters.entry, filters.changeset, filters.since]);
  const [filtersOpen, setFiltersOpen] = useState(false);

  const typesQuery = useQuery({
    queryKey: ["events.types"],
    queryFn: () => api.call("events.types"),
    staleTime: 10 * 60_000,
    retry: false,
  });
  const input = eventsInput(filters);
  const events = useInfiniteQuery({
    queryKey: ["events", "list", input],
    queryFn: ({ pageParam }) => api.call("events.list", { ...input, limit: PAGE_SIZE, ...(pageParam ? { cursor: pageParam } : {}) }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.next ?? null,
  });
  const items = events.data?.pages.flatMap((page) => page.items) ?? [];
  const types = typesQuery.data?.items ?? [];
  const byName = new Map(types.map((type) => [type.name, type]));
  const set = (next: EventFilters) => void navigate({ to: "/system/events", search: next, replace: true });
  const apply = () => set(Object.fromEntries(Object.entries(draft).filter(([, value]) => value !== undefined && value.trim().length > 0)) as EventFilters);
  const clear = () => {
    setDraft({});
    set({});
  };
  const filtered = FILTER_KEYS.some((key) => filters[key] !== undefined);
  if (access.data !== undefined && !access.data.permissions.includes("audit.read")) return <NoTabAccess />;

  return (
    <section className="system-tab" aria-labelledby="events-heading">
      <h2 id="events-heading" className="section-title">
        {t("system.tab.events")}
      </h2>
      <p className="section-text">{t("events.lede")}</p>
      <AriaButton className="filters-toggle" aria-expanded={filtersOpen} aria-controls="event-filters" onPress={() => setFiltersOpen((open) => !open)}>
        <Icon name="filter" />
        <span>{t("events.filters")}</span>
        {filtered ? (
          <span className="filters-count">
            <span aria-hidden="true">{FILTER_KEYS.filter((key) => filters[key] !== undefined).length}</span>
            <span className="visually-hidden">{t("changesets.filtersActive", { count: FILTER_KEYS.filter((key) => filters[key] !== undefined).length })}</span>
          </span>
        ) : null}
        <Icon name="chevronDown" className="filters-chevron" />
      </AriaButton>
      <form
        id="event-filters"
        className="filters"
        aria-label={t("events.filters")}
        data-testid="event-filters"
        data-open={filtersOpen ? "" : undefined}
        onSubmit={(e) => {
          e.preventDefault();
          apply();
        }}
      >
        <SelectField
          label={t("events.filter.type")}
          value={filters.type ?? "any"}
          options={eventTypeOptions(types, filters.type, i18n)}
          onChange={(type) => {
            const next = { ...draft, type: type === "any" ? undefined : type };
            setDraft(next);
            set(next);
          }}
        />
        <TextInputField label={t("events.filter.actor")} value={draft.actor ?? ""} placeholder={t("events.filter.actorPlaceholder")} onChange={(actor) => setDraft({ ...draft, actor: actor.length > 0 ? actor : undefined })} />
        <TextInputField label={t("events.filter.client")} value={draft.client ?? ""} onChange={(client) => setDraft({ ...draft, client: client.length > 0 ? client : undefined })} />
        <TextInputField label={t("events.filter.entry")} value={draft.entry ?? ""} onChange={(entry) => setDraft({ ...draft, entry: entry.length > 0 ? entry : undefined })} />
        <TextInputField label={t("events.filter.changeset")} value={draft.changeset ?? ""} onChange={(changeset) => setDraft({ ...draft, changeset: changeset.length > 0 ? changeset : undefined })} />
        <TextInputField label={t("events.filter.since")} value={draft.since ?? ""} placeholder="2026-01-01T00:00:00Z" onChange={(since) => setDraft({ ...draft, since: since.length > 0 ? since : undefined })} />
        <div className="filters-actions">
          <Button type="submit" variant="primary" size="sm" data-testid="events-apply">
            {t("events.filter.apply")}
          </Button>
          {filtered ? (
            <Button variant="quiet" size="sm" onPress={clear} data-testid="events-clear">
              {t("events.filter.clear")}
            </Button>
          ) : null}
        </div>
      </form>
      {events.isPending ? (
        <Loading label={t("common.loading")} />
      ) : events.isError ? (
        <ProblemNotice error={events.error} />
      ) : items.length === 0 ? (
        <div className="card">
          <EmptyState icon="history" title={filtered ? t("events.emptyFiltered") : t("events.empty")}>
            {filtered ? t("events.emptyText") : undefined}
          </EmptyState>
        </div>
      ) : (
        <>
          <ul className="handler-list" data-testid="event-list" aria-label={t("events.caption")}>
            {items.map((event) => (
              <EventCard key={event.id} event={event} types={byName} />
            ))}
          </ul>
          {events.hasNextPage ? (
            <div className="load-more">
              <Button onPress={() => void events.fetchNextPage()} isDisabled={events.isFetchingNextPage} data-testid="events-more">
                {events.isFetchingNextPage ? t("common.loading") : t("events.more")}
              </Button>
            </div>
          ) : null}
        </>
      )}
    </section>
  );
}

/** One event in the log: its type and retention, who and when, the entry or changeset it names, and its payload on demand. */
export function EventCard({ event, types }: { event: Event; types: ReadonlyMap<string, EventType> }) {
  const i18n = useI18n();
  const { t } = i18n;
  const adminClient = useAdminClient();
  const known = types.has(event.type);
  const retentionKey: MessageKey | undefined = RETENTION_KEYS[event.retention];
  return (
    <li className="card" data-event={event.type} data-testid="event-item">
      <div className="section-head-row">
        <div>
          <span className="cell-title" data-testid="event-type">
            {typeLabel(event.type, types, i18n.lang)}
          </span>
          {known ? (
            <span className="cell-detail">
              <code>{event.type}</code>
            </span>
          ) : null}
        </div>
        <Badge tone={event.retention === "draft" ? "neutral" : "accent"}>{retentionKey ? t(retentionKey) : event.retention}</Badge>
      </div>
      <p className="section-text" data-testid="event-actor">
        {actorWithClient(event.actor, i18n, adminClient)} · <RelativeTime value={event.at} />
      </p>
      {event.entry || event.changeset ? (
        <dl className="facts">
          {event.entry ? (
            <div>
              <dt>{t("events.entry")}</dt>
              <dd>
                <Link
                  to="/entries/$id"
                  params={{ id: event.entry }}
                  search={{}}
                  className="text-link event-id-link"
                  title={event.entry}
                  aria-label={`${t("events.entry")} ${shortId(event.entry)} (${event.entry})`}
                >
                  {shortId(event.entry)}
                </Link>
              </dd>
            </div>
          ) : null}
          {event.changeset ? (
            <div>
              <dt>{t("events.changeset")}</dt>
              <dd>
                <Link
                  to="/changesets/$id"
                  params={{ id: event.changeset }}
                  search={{}}
                  className="text-link event-id-link"
                  title={event.changeset}
                  aria-label={`${t("events.changeset")} ${shortId(event.changeset)} (${event.changeset})`}
                >
                  {shortId(event.changeset)}
                </Link>
              </dd>
            </div>
          ) : null}
        </dl>
      ) : null}
      <details>
        <summary>{t("events.payload")}</summary>
        <pre className="json-block" data-testid="event-payload">
          {JSON.stringify(event.payload, null, 2)}
        </pre>
      </details>
    </li>
  );
}
