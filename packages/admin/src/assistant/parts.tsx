// The pieces of the assistant's panel (docs/spec/13-admin.md#the-assistant-m22): the person's messages, the assistant's
// text (Markdown through @aronia-cms/richtext's parser, rendered as the admin renders rich text, never as HTML), each
// tool call as a compact row linking to its entry at the changeset, the confirmation card, the changeset card, how a
// turn ended when it wasn't an answer, and (M22-C) the element the person pointed at, as a chip.
import { useMutation, useQuery } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useEffect, useMemo, useRef, type RefObject } from "react";
import { fromMarkdown, MarkdownTooLargeError, type RichText as RichTextValue } from "@aronia-cms/richtext";
import type { JsonValue } from "@aronia-cms/client";
import { describeProblem } from "../api.js";
import { mayRun, useAccess, useAnyPreview, useApp, useHasPreview, useSite } from "../app.js";
import { siteLabelOf } from "../model/site.js";
import { ReviewText } from "../components/ReviewText.js";
import { builtInLabel } from "../components/fieldLabels.js";
import { Icon, type IconName } from "../components/icons.js";
import { ProblemNotice } from "../components/Problem.js";
import { Button, Notice, StateBadge } from "../components/ui.js";
import { useI18n, type I18n } from "../i18n/i18n.js";
import type { PlainKey } from "../i18n/types.js";
import { fieldLabel } from "../model/form.js";
import { useFormModel } from "../pages/changeset/PublishProblems.js";
import { changesetPreviewPage, entriesWithPages } from "../editor/preview/changesetPage.js";
import { fullScreenSearch } from "../editor/preview/fullScreen.js";
import { entryOf, textOf, type Item, type PendingConfirm, type PointedLabel, type StoppedTurn, type ToolOutcome, type TurnEnd } from "./conversation.js";
import type { Pointed } from "./pointing.js";
import type { JsonObject } from "./wire.js";

/** What was pointed at, in words: "Heading on Spring sale", or the one that is known. */
export function pointedWords(pointed: PointedLabel, t: I18n["t"]): string {
  if (pointed.field && pointed.title) return t("assistant.point.on", { field: pointed.field, title: pointed.title });
  return pointed.field ?? pointed.title ?? t("assistant.point.something");
}

/**
 * The pointed field's label in the admin's language, from the model's labels by the field the host named (`fieldId`);
 * the host's label (the model's default language) where the admin's model doesn't know the field.
 */
function useFieldLabel(pointed: PointedLabel | null): PointedLabel | null {
  const model = useFormModel();
  const { t } = useI18n();
  const dot = pointed?.fieldId ? pointed.fieldId.lastIndexOf(".") : -1;
  if (!pointed?.fieldId || dot < 0) return pointed;
  const owner = pointed.fieldId.slice(0, dot);
  const key = pointed.fieldId.slice(dot + 1);
  const type = model.types.get(owner);
  const object = type ? undefined : model.objects.get(owner);
  const def = (type ?? object)?.fields.find((f) => f.key === key);
  if (!def) return pointed;
  return { ...pointed, field: fieldLabel(model, type ? { type: owner } : { object: owner, usedIn: null }, def, builtInLabel(t)) };
}

/** The person's message, with what it was sent pointing at. */
export function PersonMessage({ text, pointed: sent = null }: { text: string; pointed?: PointedLabel | null }) {
  const { t } = useI18n();
  const pointed = useFieldLabel(sent);
  return (
    <div className="assistant-person" data-testid="assistant-person">
      <span className="visually-hidden">{t("assistant.you")} </span>
      {pointed ? (
        <span className="assistant-person-pointed" data-testid="assistant-person-pointed">
          <Icon name="point" />
          <span className="visually-hidden">{t("assistant.point.sentWith")} </span>
          {pointedWords(pointed, t)}
        </span>
      ) : null}
      <p className="assistant-person-text">{text}</p>
    </div>
  );
}

/** The element pointed at, above the box until it goes with the next message: its field on its entry, removable. */
export function PointedChip({ pointed, onClear }: { pointed: Pointed; onClear: () => void }) {
  const { t } = useI18n();
  const words = pointedWords(pointed, t);
  return (
    <span className="chip assistant-pointed" data-testid="assistant-pointed">
      <Icon name="point" />
      <span className="assistant-pointed-text">
        <span className="visually-hidden">{t("assistant.point.chip")} </span>
        {words}
      </span>
      <button type="button" className="assistant-pointed-clear" aria-label={t("assistant.point.clear", { what: words })} onClick={onClear} data-testid="assistant-pointed-clear">
        <Icon name="close" />
      </button>
    </span>
  );
}

/** Markdown read as the document format (never as HTML); text too large for the parser stays plain text. */
function markdownDoc(text: string): RichTextValue | null {
  try {
    return fromMarkdown(text).doc as RichTextValue;
  } catch (error) {
    if (error instanceof MarkdownTooLargeError) return null;
    throw error;
  }
}

/** The assistant's text, as Markdown rendered by the admin's rich-text renderer, with the host each external link goes to. */
export function AssistantText({ text, streaming = false }: { text: string; streaming?: boolean }) {
  const { t } = useI18n();
  const doc = useMemo(() => markdownDoc(text), [text]);
  return (
    <div className="assistant-text rich-text" data-streaming={streaming ? "" : undefined} data-testid="assistant-text">
      <span className="visually-hidden">{t("assistant.says")} </span>
      {doc ? <ReviewText value={doc} show="host" /> : <p>{text}</p>}
    </div>
  );
}

/** The row's words for a tool call: the verb by tool, with the entry's title, the locale or what was searched for. */
export function toolWords(tool: string, input: JsonObject, title: string | null, i18n: Pick<I18n, "t">, done = true): string {
  const { t } = i18n;
  const name = title ?? t("assistant.tool.anEntry");
  const locale = textOf(input["locale"]);
  const words = ((): string => {
    switch (tool) {
      case "get_entry":
        return t("assistant.tool.get_entry", { title: name });
      case "find_entries":
        return t("assistant.tool.find_entries");
      case "search":
        return t("assistant.tool.search", { query: textOf(input["q"]) ?? textOf(input["query"]) ?? "…" });
      case "list_tree":
        return t("assistant.tool.list_tree");
      case "where_used":
        return t("assistant.tool.where_used", { title: name });
      case "get_history":
        return t("assistant.tool.get_history", { title: name });
      case "get_version":
        return t("assistant.tool.get_version", { title: name });
      case "diff_versions":
        return t("assistant.tool.diff_versions", { title: name });
      case "get_changeset":
        return t("assistant.tool.get_changeset");
      case "validate_changeset":
        return t("assistant.tool.validate_changeset");
      case "list_redirects":
        return t("assistant.tool.list_redirects");
      case "check_address":
        return t("assistant.tool.check_address", { address: textOf(input["address"]) ?? "…" });
      case "request_review":
        return t("assistant.tool.request_review");
      case "create_entry":
        return t("assistant.tool.create_entry", { title: name });
      case "update_entry":
        return t("assistant.tool.update_entry", { title: name });
      case "add_locale":
        return t("assistant.tool.add_locale", { title: name, locale: locale ?? "" });
      // Asked for, not done (waiting, declined, expired, refused): not in the past tense.
      case "delete_entry":
        return t(done ? "assistant.tool.delete_entry" : "assistant.tool.ask.delete_entry", { title: name });
      case "move_entry":
        return t(done ? "assistant.tool.move_entry" : "assistant.tool.ask.move_entry", { title: name });
      case "restore_version":
        return t("assistant.tool.restore_version", { title: name });
      default:
        return t("assistant.tool.other", { tool });
    }
  })();
  return locale && tool !== "add_locale" ? `${words} (${locale})` : words;
}

/** Refusals the panel says in its own words; others keep the host's message. */
const REFUSALS: { readonly [reason: string]: PlainKey } = {
  draftLeased: "assistant.refused.draftLeased",
  missingPermission: "assistant.refused.missingPermission",
  changesetNotOpen: "assistant.refused.changesetNotOpen",
  entry: "assistant.refused.notFound",
  tool: "assistant.refused.notFound",
  nothingToReview: "assistant.refused.nothingToReview",
  declined: "assistant.refused.declined",
  expired: "assistant.refused.expired",
  notRun: "assistant.refused.notRun",
  outcomeUnknown: "assistant.refused.outcomeUnknown",
};

const OUTCOME_ICONS: { readonly [outcome in ToolOutcome]: IconName } = {
  running: "clock",
  ok: "check",
  refused: "alert",
  confirm: "info",
  declined: "close",
  expired: "clock",
  notRun: "close",
  unknown: "alert",
  waiting: "clock",
};

/** The title of the entry a tool call is about: the result's, else read (in the conversation's changeset). */
function useEntryTitle(id: string | null, known: string | null, changeset: string | null): string | null {
  const { api } = useApp();
  const read = useQuery({
    queryKey: ["entry-title", id, changeset, "assistant"],
    enabled: id !== null && known === null,
    staleTime: 60_000,
    queryFn: async () => {
      try {
        return (await api.call("entries.get", { entry: id!, ...(changeset ? { changeset } : {}) })).sys.title;
      } catch {
        return null;
      }
    },
  });
  return known ?? read.data ?? null;
}

/** A tool call as a compact row: what it did, linking to the entry at the changeset; a refusal's reason in words. */
export function ToolRow({ item, changeset }: { item: Extract<Item, { kind: "tool" }>; changeset: string | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  const entry = entryOf(item);
  const title = useEntryTitle(entry?.id ?? null, entry?.title ?? null, changeset);
  const words = toolWords(item.tool, item.input, title, i18n, item.outcome === "ok");
  const reasonKey = item.reason !== null ? REFUSALS[item.reason] : undefined;
  const why =
    item.outcome === "refused" || item.outcome === "declined" || item.outcome === "expired" || item.outcome === "notRun" || item.outcome === "unknown"
      ? reasonKey
        ? t(reasonKey)
        : (item.message ?? t("assistant.refused.other"))
      : item.outcome === "confirm"
        ? t("assistant.tool.waiting")
        : item.outcome === "waiting"
          ? t("assistant.tool.after")
          : null;
  const status = t(`assistant.outcome.${item.outcome}` as PlainKey);
  const deleted = item.tool === "delete_entry" && item.outcome === "ok";
  return (
    <div className="assistant-tool" data-outcome={item.outcome} data-testid="assistant-tool">
      <span className="assistant-tool-icon" aria-hidden="true">
        {item.outcome === "running" ? <span className="spinner" /> : <Icon name={OUTCOME_ICONS[item.outcome]} />}
      </span>
      <span className="assistant-tool-text">
        <span className="visually-hidden">{status}: </span>
        {entry && !deleted ? (
          <Link
            to="/entries/$id"
            params={{ id: entry.id }}
            search={{ ...(entry.locale ? { locale: entry.locale } : {}), ...(changeset ? { changeset } : {}) }}
            className="assistant-tool-link"
          >
            {words}
          </Link>
        ) : (
          <span>{words}</span>
        )}
        {why ? <span className="assistant-tool-why">{why}</span> : null}
      </span>
    </div>
  );
}

/** What a dry run showed, as lines: the entry, the addresses a move changes, who may read it after, the warnings. */
function dryRunLines(dryRun: JsonObject, i18n: Pick<I18n, "t">): string[] {
  const { t } = i18n;
  const lines: string[] = [];
  const isObj = (v: JsonValue | undefined): v is JsonObject => typeof v === "object" && v !== null && !Array.isArray(v);
  const moved = dryRun["moved"];
  if (isObj(moved) && Array.isArray(moved["routes"])) {
    for (const route of moved["routes"].filter(isObj).slice(0, 5)) {
      const from = textOf(route["from"]);
      const to = textOf(route["to"]);
      if (from && to) lines.push(t("assistant.confirm.moves", { from, to }));
    }
    const total = typeof moved["total"] === "number" ? moved["total"] : 0;
    if (total > 5) lines.push(t("assistant.confirm.moreMoves", { count: total - 5 }));
  }
  const visibility = dryRun["visibility"];
  if (isObj(visibility) && typeof visibility["count"] === "number" && visibility["count"] > 0) {
    lines.push(t("assistant.confirm.visibility", { count: visibility["count"] }));
  }
  if (Array.isArray(dryRun["warnings"])) {
    for (const warning of dryRun["warnings"].filter(isObj)) {
      const message = textOf(warning["message"]);
      if (message) lines.push(message);
    }
  }
  return lines;
}

/** The built-in writes: they go into the conversation's changeset. A module's own tool may write anywhere. */
const CHANGESET_TOOLS = new Set(["create_entry", "update_entry", "add_locale", "delete_entry", "move_entry", "restore_version", "request_review"]);

/** An object's values as lines, for a tool the panel has no words for. */
function valueLines(value: JsonObject): string[] {
  return Object.entries(value).map(([key, v]) => {
    const text = typeof v === "string" ? v : JSON.stringify(v);
    return `${key}: ${text.length > 300 ? `${text.slice(0, 300)}…` : text}`;
  });
}

/** The confirmation card: what the write is, what its dry run showed, and Apply / Don't. */
export function ConfirmCard({
  pending,
  changeset,
  busy,
  onAnswer,
  autoFocus = false,
  headingRef: given,
}: {
  pending: PendingConfirm;
  changeset: string | null;
  busy: boolean;
  onAnswer: (apply: boolean) => void;
  /** Moves focus to the card's heading when it appears (the panel's box can't take a message meanwhile). */
  autoFocus?: boolean;
  headingRef?: RefObject<HTMLHeadingElement | null>;
}) {
  const own = useRef<HTMLHeadingElement>(null);
  const headingRef = given ?? own;
  useEffect(() => {
    if (autoFocus) headingRef.current?.focus();
    // When it appears only: shown again later, the panel takes the focus here itself.
  }, []);
  const i18n = useI18n();
  const { t } = i18n;
  const entryView = pending.dryRun["entry"];
  const sys = typeof entryView === "object" && entryView !== null && !Array.isArray(entryView) ? entryView["sys"] : null;
  const known = typeof sys === "object" && sys !== null && !Array.isArray(sys) ? textOf(sys["title"]) : null;
  const id = textOf(pending.input["entry"]);
  const title = useEntryTitle(known === null ? id : null, known, changeset);
  const name = title ?? t("assistant.tool.anEntry");
  const inChangeset = CHANGESET_TOOLS.has(pending.tool);
  const heading =
    pending.tool === "delete_entry"
      ? t("assistant.confirm.delete", { title: name })
      : pending.tool === "move_entry"
        ? t("assistant.confirm.move", { title: name })
        : inChangeset
          ? t("assistant.confirm.other", { action: toolWords(pending.tool, pending.input, title, i18n) })
          : t("assistant.confirm.tool", { tool: pending.tool });
  const lines = inChangeset ? dryRunLines(pending.dryRun, i18n) : [];
  return (
    <section className="assistant-confirm" aria-labelledby={`confirm-${pending.toolCall}`} data-testid="assistant-confirm">
      <h3 id={`confirm-${pending.toolCall}`} ref={headingRef} tabIndex={-1} className="assistant-confirm-title">
        {heading}
      </h3>
      <p className="assistant-confirm-text">{t(inChangeset ? "assistant.confirm.text" : "assistant.confirm.outside")}</p>
      {inChangeset ? null : (
        <>
          <ValueList title={t("assistant.confirm.asks")} lines={valueLines(pending.input)} />
          <ValueList title={t("assistant.confirm.would")} lines={valueLines(pending.dryRun)} />
        </>
      )}
      {lines.length > 0 ? (
        <ul className="assistant-confirm-list">
          {lines.map((line, i) => (
            <li key={i}>{line}</li>
          ))}
        </ul>
      ) : null}
      <div className="assistant-confirm-actions">
        <Button variant="primary" size="sm" onPress={() => onAnswer(true)} isDisabled={busy} data-testid="assistant-apply">
          {t("assistant.confirm.apply")}
        </Button>
        <Button size="sm" onPress={() => onAnswer(false)} isDisabled={busy} data-testid="assistant-decline">
          {t("assistant.confirm.decline")}
        </Button>
      </div>
    </section>
  );
}

function ValueList({ title, lines }: { title: string; lines: readonly string[] }) {
  if (lines.length === 0) return null;
  return (
    <>
      <p className="assistant-confirm-text">{title}</p>
      <ul className="assistant-confirm-list">
        {lines.map((line, i) => (
          <li key={i}>{line}</li>
        ))}
      </ul>
    </>
  );
}

/** The conversation's changeset: its title, how many entries it changes, Open (its page) and Preview (full screen). */
export function ChangesetCard({ id, title, onNavigate }: { id: string; title: string; onNavigate?: () => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const anyPreview = useAnyPreview();
  const hasPreview = useHasPreview();
  const { sites } = useSite();
  const access = useAccess();
  const navigate = useNavigate();
  const read = useQuery({ queryKey: ["changeset", id, "get"], queryFn: () => api.call("changesets.get", { changeset: id }), staleTime: 10_000 });
  const count = read.data?.entries.length ?? 0;
  const preview = useMutation({
    mutationFn: async () => {
      // On a site the changeset touches that has a preview address here (each site's own).
      const page = await changesetPreviewPage(api, id, entriesWithPages((read.data?.entries ?? []).map((e) => ({ entry: e.id, changes: e.changes }))), hasPreview);
      if (page === "nothing") throw new Error(t("review.preview.nothing"));
      if (page === "noSite") throw new Error(t("review.preview.noSite"));
      return page;
    },
    onSuccess: (page) => {
      onNavigate?.();
      void navigate({ to: "/preview", search: fullScreenSearch({ site: page.site, changeset: id, path: page.path, locale: page.locale, from: `/changesets/${id}` }) });
    },
  });
  const touched = read.data?.sites ?? [];
  const mayPreview = anyPreview && count > 0 && mayRun(access.data, "preview.createToken");
  const canPreview = mayPreview && (touched.length === 0 || touched.some(hasPreview));
  // Its sites have no preview address here: said in Preview's place.
  const noPreview = mayPreview && !canPreview;
  return (
    <section className="assistant-changeset" aria-label={t("assistant.changeset.label")} data-testid="assistant-changeset">
      <div className="assistant-changeset-head">
        <span className="assistant-changeset-dot" aria-hidden="true" />
        <span className="assistant-changeset-title">{read.data?.title ?? title}</span>
        {read.data && read.data.state !== "open" ? <StateBadge state={read.data.state} /> : null}
      </div>
      <p className="assistant-changeset-count">{read.data ? t("assistant.changeset.count", { count }) : t("common.loading")}</p>
      <div className="assistant-changeset-actions">
        <Link to="/changesets/$id" params={{ id }} search={{}} className="button button-secondary button-sm" onClick={() => onNavigate?.()} data-testid="assistant-changeset-open">
          <Icon name="review" />
          {t("assistant.changeset.open")}
        </Link>
        {canPreview ? (
          <Button size="sm" icon="fullScreen" onPress={() => preview.mutate()} isPending={preview.isPending} data-testid="assistant-changeset-preview">
            {t("assistant.changeset.preview")}
          </Button>
        ) : null}
      </div>
      {noPreview ? (
        <p className="assistant-changeset-problem" data-testid="assistant-changeset-no-preview">
          {t("review.preview.unavailable", { sites: i18n.list(touched.map((site) => siteLabelOf(sites, site, i18n.lang))) })}
        </p>
      ) : null}
      {preview.isError ? <p className="assistant-changeset-problem">{describeProblem(preview.error, i18n).message}</p> : null}
    </section>
  );
}

/** How a turn ended, in words (a screen reader hears them as the panel shows them). */
export function turnEndWords(end: TurnEnd, t: I18n["t"]): string {
  const key: PlainKey =
    end.stop === "steps"
      ? "assistant.end.steps"
      : end.stop === "budget"
        ? "assistant.end.budget"
        : end.stop === "outputLimit"
          ? "assistant.end.outputLimit"
          : end.stop === "sessionEnded"
            ? "assistant.end.sessionEnded"
            : end.stop === "notPermitted"
              ? "assistant.end.notPermitted"
              : end.reason === "turnRunning"
                ? "assistant.end.turnRunning"
                : end.reason === "brokenOff"
                  ? "assistant.end.brokenOff"
                  : "assistant.end.failed";
  return t(key);
}

/** How a turn ended when it wasn't an answer or a question: the step limit, the budget, a failure… */
export function TurnEndNotice({ end }: { end: TurnEnd }) {
  const { t } = useI18n();
  return (
    <Notice tone={end.stop === "failed" || end.stop === "sessionEnded" || end.stop === "notPermitted" ? "danger" : "warning"} testId="assistant-end" reason={end.stop}>
      <p>{turnEndWords(end, t)}</p>
      {end.stop === "failed" && end.reason !== "turnRunning" && end.problem ? <p className="notice-hint">{end.problem}</p> : null}
    </Notice>
  );
}

/** A refusal before the turn started, with a way on where there is one (a new conversation). */
export function TurnProblem({ error, onNewConversation }: { error: unknown; onNewConversation: () => void }) {
  const i18n = useI18n();
  const view = describeProblem(error, i18n);
  const fresh = view.reason === "conversationTooLong" || view.reason === "changesetNotOpen" || view.reason === "modelChanged";
  return (
    <ProblemNotice problem={view}>
      {fresh ? (
        <Button size="sm" onPress={onNewConversation}>
          {i18n.t("assistant.new")}
        </Button>
      ) : null}
    </ProblemNotice>
  );
}

/** What became of a turn that was cut short, in words: how, and what it changed or may have. */
export function stoppedWords(stopped: StoppedTurn, t: I18n["t"]): string {
  const how = t(stopped.how === "stopped" ? "assistant.cut.stopped" : stopped.how === "broke" ? "assistant.cut.broke" : "assistant.cut.reloaded");
  const what = t(
    stopped.early
      ? stopped.how === "stopped"
        ? "assistant.cut.early"
        : "assistant.cut.unheardEarly"
      : stopped.changes.length === 0
        ? stopped.how === "stopped"
          ? "assistant.cut.nothing"
          : "assistant.cut.unheard"
        : stopped.changes.some((item) => item.outcome === "unknown")
          ? "assistant.cut.unsure"
          : "assistant.cut.changes",
  );
  return `${how} ${what}`;
}

/**
 * A turn that was cut short: stopped by the person, the connection broken off, or the page reloaded under it. The host's
 * conversation didn't come back, so the model won't remember it: what it changed, or may have, is named here and stays
 * in the changeset. When no step had started, the message went back into the box.
 */
export function StoppedNotice({ stopped, changeset }: { stopped: StoppedTurn; changeset: string | null }) {
  const { t } = useI18n();
  return (
    <>
      {stopped.person !== null ? <PersonMessage text={stopped.person} /> : null}
      <Notice tone={stopped.how === "stopped" ? "info" : "warning"} testId="assistant-stopped">
        <p>{stoppedWords(stopped, t)}</p>
        {stopped.changes.length > 0 ? (
          <ul className="assistant-stopped-list">
            {stopped.changes.map((item) => (
              <li key={item.key}>
                <ToolRow item={item} changeset={changeset} />
              </li>
            ))}
          </ul>
        ) : null}
        {stopped.early ? null : <p className="notice-hint">{t("assistant.stoppedForgets")}</p>}
      </Notice>
    </>
  );
}
