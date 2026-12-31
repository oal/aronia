// System › Events (docs/spec/13-admin.md#system): the event log, newest first, a page at a time, with its filters in the panel
// and in the address (`/admin/system/events?type=entry.*&actor=me`). The type picker comes from events.types. Each event is a
// row: what, who and when, with its entry and changeset by their short ids beside, and what it recorded under it on a press.
import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useEffect, useId, useState } from "react";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useAccess, useAdminClient, useApp } from "../../app.js";
import { DocumentPage, EmptyDocument, Read } from "../../components/DocumentPage.js";
import { ListFiltersButton, ListPanel } from "../../components/ListPanel.js";
import { Icon } from "../../components/icons.js";
import { Badge, Button, InputError, RelativeTime, SelectField, TextInputField, type Option } from "../../components/ui.js";
import { useUnreadable } from "../../components/unreadable.js";
import { useI18n, type I18n } from "../../i18n/i18n.js";
import type { MessageKey, PlainKey } from "../../i18n/types.js";
import { eventTypeLabel, type EventType } from "../../model/eventLabels.js";
import { actorWithClient } from "../../model/review.js";
import { dayOf, EVENT_FILTER_KEYS as FILTER_KEYS, eventsInput, startOfDay, withinDay, type EventFilters } from "./eventFilters.js";
import { NoTabAccess, useSystemTrail } from "./System.js";
import { groupEvents } from "./Webhooks.js";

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
      options.push({ id: type.name, label: eventTypeLabel(type.name, type, i18n) });
    }
  }
  if (current && current !== "any" && !options.some((option) => option.id === current)) {
    options.push({ id: current, label: eventTypeLabel(current, types.find((e) => e.name === current), i18n) });
  }
  return options;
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
  const trail = useSystemTrail("events");
  const [draft, setDraft] = useState<EventFilters>(filters);
  useEffect(() => setDraft(filters), [filters.type, filters.actor, filters.client, filters.entry, filters.changeset, filters.since]);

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
  const active = FILTER_KEYS.filter((key) => filters[key] !== undefined).length;
  if (access.data !== undefined && !access.data.permissions.includes("audit.read")) return <NoTabAccess page="events" />;

  return (
    <DocumentPage title={t("system.tab.events")} trail={trail} lede={t("events.lede")} tools={<ListFiltersButton active={active} search={false} />}>
      <ListPanel name={t("system.tab.events")} active={active} onClear={clear} count={events.data === undefined ? null : t(events.hasNextPage ? "events.countMore" : "events.count", { count: items.length })}>
        <form
          className="panel-filters"
          aria-label={t("events.filters")}
          data-testid="event-filters"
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
          <TextInputField label={t("events.filter.client")} value={draft.client ?? ""} placeholder={t("events.filter.clientPlaceholder")} onChange={(client) => setDraft({ ...draft, client: client.length > 0 ? client : undefined })} />
          <TextInputField label={t("events.filter.entry")} value={draft.entry ?? ""} onChange={(entry) => setDraft({ ...draft, entry: entry.length > 0 ? entry : undefined })} />
          <TextInputField label={t("events.filter.changeset")} value={draft.changeset ?? ""} onChange={(changeset) => setDraft({ ...draft, changeset: changeset.length > 0 ? changeset : undefined })} />
          <SinceField value={draft.since} onChange={(since) => setDraft({ ...draft, since })} />
          <Button type="submit" size="sm" data-testid="events-apply">
            {t("events.filter.apply")}
          </Button>
        </form>
      </ListPanel>
      <Read query={events}>
        {() =>
          items.length === 0 ? (
            <EmptyDocument icon="history" title={t(active > 0 ? "events.emptyFiltered" : "events.empty")}>
              {active > 0 ? t("events.emptyText") : undefined}
            </EmptyDocument>
          ) : (
            <>
              <ul className="table-card event-log" data-testid="event-list" aria-label={t("events.caption")}>
                {items.map((event) => (
                  <EventRow key={event.id} event={event} types={byName} />
                ))}
              </ul>
              {events.hasNextPage ? (
                <div className="load-more">
                  <Button onPress={() => void events.fetchNextPage()} isPending={events.isFetchingNextPage} data-testid="events-more">
                    {events.isFetchingNextPage ? t("common.loading") : t("events.more")}
                  </Button>
                </div>
              ) : null}
            </>
          )
        }
      </Read>
    </DocumentPage>
  );
}

/** The day the log starts from. The address and the host have the instant that day begins here; a time within the day (a link made elsewhere) is said, and kept until another day is chosen. */
function SinceField({ value, onChange }: { value: string | undefined; onChange: (since: string | undefined) => void }) {
  const { t, dateTime } = useI18n();
  const id = useId();
  const shown = dayOf(value);
  const unreadable = useUnreadable(shown);
  const exact = value !== undefined && withinDay(value);
  const errorId = `${id}-unreadable`;
  const describedBy = [exact ? `${id}-exact` : null, unreadable.bad ? errorId : null].filter((part): part is string => part !== null).join(" ") || undefined;
  return (
    <div className="field">
      <label className="field-label" htmlFor={id}>
        {t("events.filter.since")}
      </label>
      <input
        id={id}
        className="input input-date"
        type="date"
        value={shown}
        onChange={(e) => onChange(startOfDay(e.target.value))}
        aria-invalid={unreadable.bad || undefined}
        aria-describedby={describedBy}
        {...unreadable.on}
      />
      {unreadable.bad ? (
        <InputError id={errorId}>{t("date.unreadable")}</InputError>
      ) : unreadable.held ? (
        <InputError held>{t("date.unreadable")}</InputError>
      ) : null}
      {exact ? (
        <p className="field-description" id={`${id}-exact`}>
          {t("events.filter.sinceExact", { when: dateTime(value) })}
        </p>
      ) : null}
    </div>
  );
}

/** One event in the log: what happened, who did it and when, the entry and changeset it names, and what it recorded on a press. */
export function EventRow({ event, types }: { event: Event; types: ReadonlyMap<string, EventType> }) {
  const i18n = useI18n();
  const { t } = i18n;
  const adminClient = useAdminClient();
  const [open, setOpen] = useState(false);
  const id = useId();
  const retentionKey: MessageKey | undefined = RETENTION_KEYS[event.retention];
  return (
    <li className="event-row" data-event={event.type} data-testid="event-item">
      <button type="button" className="event-what" aria-expanded={open} aria-controls={open ? `${id}-more` : undefined} aria-describedby={`${id}-by`} onClick={() => setOpen(!open)} data-testid="event-type">
        <Icon name={open ? "chevronDown" : "chevronRight"} />
        <span>{eventTypeLabel(event.type, types.get(event.type), i18n)}</span>
      </button>
      <p className="event-by" id={`${id}-by`} data-testid="event-actor">
        <span>{actorWithClient(event.actor, i18n, adminClient)}</span> <RelativeTime value={event.at} />
      </p>
      {event.entry || event.changeset ? (
        <p className="event-ids">
          {event.entry ? (
            <span>
              {t("events.entry")}{" "}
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
            </span>
          ) : null}
          {event.changeset ? (
            <span>
              {t("events.changeset")}{" "}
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
            </span>
          ) : null}
        </p>
      ) : null}
      {open ? (
        <div className="event-more" id={`${id}-more`} data-testid="event-more">
          <p className="event-more-head">
            <code>{event.type}</code>
            <Badge tone={event.retention === "draft" ? "neutral" : "accent"}>{retentionKey ? t(retentionKey) : event.retention}</Badge>
            <span>{i18n.dateTime(event.at)}</span>
          </p>
          {/* It scrolls: the keyboard reaches it. A group: several can be open, and each would be a landmark as a region. */}
          <pre className="json-block" role="group" aria-label={t("events.payload")} tabIndex={0} data-testid="event-payload">
            {JSON.stringify(event.payload, null, 2)}
          </pre>
        </div>
      ) : null}
    </li>
  );
}
