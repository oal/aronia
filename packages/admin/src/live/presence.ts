// Who has an entry open in an editing form, and which agents wrote to it in the last minute (docs/spec/13-admin.md#presence).
// One read holds everyone the person may see, and each list and form picks out its entries, so a change of presence never loads
// a tree again. Presence that isn't read, or can't be, shows nothing.
import { useCallback, useEffect } from "react";
import { useQueries, useQuery } from "@tanstack/react-query";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { leavePresenceOnExit } from "../api.js";
import { mayRun, useAccess, useAdminClient, useApp, useIsMe } from "../app.js";
import { TabPresence } from "../editor/lease.js";
import type { EditorTarget } from "../editor/session.js";
import { useI18n } from "../i18n/i18n.js";
import { actorName, actorWithClient, changesetTitle, throughAgent } from "../model/review.js";
import { useLivePoll } from "./poll.js";

export type EntryPresence = AuthoringResult<"presence.list">["items"][number];

const POLL_MS = 30_000;
/** How often a form says that it is open, when the host doesn't say (it answers `reportAfter`). */
const REPORT_S = 15;

const NOBODY: readonly EntryPresence[] = [];

/** Whether presence is on, and this person may run the operation: unknown counts as no. */
function usePresenceOn(operation: "presence.list" | "presence.report"): boolean {
  const { config } = useApp();
  const access = useAccess();
  return config.live && access.data !== undefined && mayRun(access.data, operation);
}

/** Everyone else present in this entry, in any language or layer the person may see. */
export function usePresence(entry: string): readonly EntryPresence[] {
  const { api } = useApp();
  const isMe = useIsMe();
  const select = useCallback((all: readonly EntryPresence[]) => all.filter((p) => p.entry === entry && !isMe(p.actor)), [entry, isMe]);
  const { data } = useQuery({
    queryKey: ["presence"],
    queryFn: async (): Promise<readonly EntryPresence[]> => (await api.call("presence.list", {})).items,
    select,
    enabled: usePresenceOn("presence.list"),
    // (A list draws a row at a time: each would read it anew.)
    staleTime: 10_000,
    refetchInterval: useLivePoll(POLL_MS),
    retry: false,
  });
  return data ?? NOBODY;
}

let forms: TabPresence | null = null;

/** Says that the form is open for as long as the person edits and the tab is visible, and that it closed. */
export function useReportPresence(target: EditorTarget, editing: boolean): void {
  const { api, session } = useApp();
  const on = usePresenceOn("presence.report") && editing;
  const { entry, locale, changeset } = target;
  useEffect(() => {
    if (!on) return;
    const at = { entry, locale, ...(changeset ? { changeset } : { target: "shared" }) };
    const tabs = (forms ??= new TabPresence("aronia-admin-presence"));
    const key = `${entry}|${locale ?? ""}|${changeset ?? ""}`;
    let timer: ReturnType<typeof setTimeout> | undefined;
    let over = false;
    let here = false;
    const report = async () => {
      clearTimeout(timer);
      let after = REPORT_S;
      if (document.visibilityState !== "hidden") {
        try {
          here = true;
          const { reportAfter } = await api.call("presence.report", at);
          if (reportAfter > 0) after = reportAfter;
        } catch {
          // It is only shown to others: the next report tries again.
        }
      }
      if (over) return;
      clearTimeout(timer);
      timer = setTimeout(() => void report(), after * 1000);
    };
    const onVisible = () => {
      if (document.visibilityState === "visible") void report();
    };
    const onExit = () => {
      if (here && !tabs.shared(key)) leavePresenceOnExit(session, { entry, locale, changeset });
    };
    tabs.open(key);
    void report();
    document.addEventListener("visibilitychange", onVisible);
    window.addEventListener("pagehide", onExit);
    return () => {
      over = true;
      clearTimeout(timer);
      document.removeEventListener("visibilitychange", onVisible);
      window.removeEventListener("pagehide", onExit);
      const shared = tabs.shared(key);
      tabs.close(key);
      if (here && !shared) void api.call("presence.leave", at).catch(() => undefined);
    };
  }, [on, api, session, entry, locale, changeset]);
}

/** Somebody else at an entry, as a screen shows them. */
export interface Present {
  key: string;
  name: string;
  agent: boolean;
}

/** What presence and a lease both say of somebody. */
export interface Holding {
  actor: EntryPresence["actor"];
  name: string | null;
  /** The layer they work in: null for the shared draft. */
  changeset: string | null;
}

/**
 * These people and agents in words, each once whatever they have open. An agent is the person it works for, its client and the changeset
 * it writes in, by its title once that is read.
 */
export function usePresent(holdings: readonly Holding[]): readonly Present[] {
  const { api } = useApp();
  const { t } = useI18n();
  const access = useAccess();
  const isMe = useIsMe();
  const adminClient = useAdminClient();
  const each = new Map<string, Holding & { agent: boolean }>();
  for (const h of holdings) {
    if (isMe(h.actor)) continue;
    const agent = throughAgent(h.actor, adminClient);
    const key = `${h.actor.id}|${agent ? h.actor.client : ""}`;
    const before = each.get(key);
    if (before === undefined || (before.changeset === null && h.changeset !== null)) each.set(key, { ...h, agent });
  }
  const people = [...each];
  const layers = [...new Set(people.flatMap(([, p]) => (p.agent && p.changeset !== null ? [p.changeset] : [])))];
  const changesets = useQueries({
    queries: layers.map((id) => ({
      queryKey: ["changeset", id, "get"],
      queryFn: () => api.call("changesets.get", { changeset: id }),
      enabled: access.data !== undefined && mayRun(access.data, "changesets.get"),
      staleTime: 5 * 60_000,
      retry: false,
    })),
  });
  return people.map(([key, p]) => {
    const actor = { ...p.actor, name: p.name };
    if (!p.agent) return { key, agent: false, name: actorWithClient(actor, { t }, adminClient) };
    const who = actorName(actor, { t });
    const client = p.actor.client ?? t("people.someAgent");
    // A service works for itself: its client is its name.
    if (who === client) return { key, agent: true, name: who };
    const changeset = p.changeset === null ? undefined : changesets[layers.indexOf(p.changeset)]?.data;
    return { key, agent: true, name: changeset === undefined ? t("presence.agent", { who, client }) : t("presence.agentIn", { who, client, changeset: changesetTitle(changeset, { t }) }) };
  });
}
