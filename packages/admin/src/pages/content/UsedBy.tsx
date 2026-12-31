// What uses an entry, said before it is deleted or unpublished (docs/spec/13-admin.md#content): entries.whereUsed as the
// form's layer has it, each entry once, and what happens to those uses. The rules are the core's: published content that
// must have it holds it back (`referenced`), an optional reference is left out on the site, a link in text keeps its words.
// The core leaves uses in places the person can't read out without a word, so none found is never "nothing uses it".
import { useQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import type { AuthoringClient, AuthoringResult } from "@aronia-cms/client/authoring";
import { mayRun, useAccess, useApp } from "../../app.js";
import { Loading } from "../../components/Problem.js";
import { Button, Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { usesByEntry } from "../../model/uses.js";
import { useFormModel } from "../changeset/PublishProblems.js";

type Row = AuthoringResult<"entries.whereUsed">["items"][number];

/** How many are linked, how many rows a read asks for, and how many reads are made at most to find the ones to link. */
const SHOWN = 3;
const LIMIT = 200;
const READS = 5;

/** An entry that uses it, and how. */
interface User {
  id: string;
  type: string;
  title: string | null;
  locale: string | null;
  /** On the site, in a field that must have a value. */
  required: boolean;
  /** On the site, in a field that is left empty without it. */
  optional: boolean;
  /** On the site, as a link in a text. */
  link: boolean;
  /** In a draft, in a field of its own (not a link in a text). */
  drafted: boolean;
}

interface Uses {
  users: readonly User[];
  /** Every use the person can see is among them. */
  complete: boolean;
  /** Whether the entry is on the site now, in some language. */
  live: boolean;
}

function usersOf(rows: readonly Row[], entry: string): User[] {
  const others = rows.filter((row) => row.from.id !== entry);
  return [...usesByEntry(others, null)].map(([id, row]) => {
    const own = others.filter((r) => r.from.id === id);
    const published = own.filter((r) => r.published);
    return {
      id,
      type: row.summary?.type ?? row.from.type,
      title: row.summary?.title ?? row.from.sys.title,
      locale: row.summary?.locale ?? row.locale,
      required: published.some((r) => r.required),
      optional: published.some((r) => !r.required && r.kind !== "richTextLink"),
      link: published.some((r) => !r.required && r.kind === "richTextLink"),
      drafted: own.some((r) => !r.published && r.kind !== "richTextLink"),
    };
  });
}

async function readUses(api: AuthoringClient, entry: string, changeset: string | null): Promise<Uses> {
  const layer = changeset ? { changeset } : {};
  const live = api
    .call("entries.get", { entry, ...layer })
    // In a language besides the one read it may be on the site still: only one language says it for all.
    .then(({ sys }) => sys.status !== "unpublished" || (sys.locales?.length ?? 0) > 1)
    .catch(() => true);
  const rows: Row[] = [];
  let next: string | null = null;
  // A page can be short, or empty, with more after it: uses the person can't read are left out of it.
  for (let read = 0; read < READS; read++) {
    const page: AuthoringResult<"entries.whereUsed"> = await api.call("entries.whereUsed", { entry, limit: LIMIT, ...layer, ...(next ? { cursor: next } : {}) });
    rows.push(...page.items);
    next = page.next ?? null;
    if (next === null || usersOf(rows, entry).length > SHOWN) break;
  }
  return { users: usersOf(rows, entry), complete: next === null, live: await live };
}

/** Where `entry` is used, read anew each time it is asked before an act (`enabled`). */
export function useUses(entry: string, changeset: string | null, enabled: boolean) {
  const { api } = useApp();
  const may = mayRun(useAccess().data, "entries.whereUsed");
  return useQuery({ queryKey: ["uses-before", entry, changeset], enabled: enabled && may, queryFn: () => readUses(api, entry, changeset), retry: false, gcTime: 0, refetchOnWindowFocus: false });
}

export function UsedBy({
  uses,
  act,
  request,
  changeset,
  refused,
  onLeave,
}: {
  uses: ReturnType<typeof useUses>;
  act: "delete" | "unpublish";
  /** It is recorded in a request, and happens when that is published. */
  request: boolean;
  /** The layer the uses are read in, for their links. */
  changeset: string | null;
  /** The core refused the act, because published content must have the entry. */
  refused: boolean;
  /** A use is opened: the dialog has done its part. */
  onLeave: () => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const model = useFormModel();
  if (uses.isError)
    return (
      <Notice tone="warning" role="status" testId="uses-failed">
        <p>{t("content.uses.failed")}</p>
        <div className="buttons">
          <Button size="sm" onPress={() => void uses.refetch()} isDisabled={uses.isFetching}>
            {t("common.retry")}
          </Button>
        </div>
      </Notice>
    );
  if (!uses.data) return uses.isFetching ? <Loading label={t("content.uses.checking")} /> : null;
  const { users, complete, live } = uses.data;
  const required = users.filter((u) => u.required);
  const hidden = refused && complete && required.length === 0 ? <p>{t(`content.uses.hidden.${act}`)}</p> : null;
  if (users.length === 0) {
    if (hidden) return <Notice tone="warning" role="status" testId="uses">{hidden}</Notice>;
    return complete ? (
      <p className="muted" role="status" data-testid="uses-none">
        {t(changeset ? "content.uses.noneRequest" : "content.uses.none")}
      </p>
    ) : null;
  }
  const pages = users.every((u) => model.types.get(u.type)?.hasRoute === true);
  const count = users.length;
  const rest = count - SHOWN;
  const title = complete ? t(pages ? "content.uses.pages" : "content.uses.entries", { count }) : t(pages ? "content.uses.pagesMore" : "content.uses.entriesMore", { count: i18n.number(count) });
  const titleOf = (u: User) => u.title ?? t("entry.untitled");
  const names = i18n.list([
    ...required.slice(0, SHOWN).map((u) => t("content.uses.name", { title: titleOf(u) })),
    ...(required.length > SHOWN ? [t("content.uses.others", { count: required.length - SHOWN })] : []),
  ]);
  // Refused, nothing happens to any of them. In a request it is refused later, when that is published.
  const happens = !refused;
  return (
    <Notice tone="warning" role="status" testId="uses" title={title}>
      <ul className="uses-list">
        {users.slice(0, SHOWN).map((u) => (
          <li key={u.id}>
            <Link to="/entries/$id" params={{ id: u.id }} search={{ ...(u.locale ? { locale: u.locale } : {}), ...(changeset ? { changeset } : {}) }} className="text-link" onClick={onLeave}>
              {titleOf(u)}
            </Link>
          </li>
        ))}
        {rest > 0 ? <li>{complete ? t("content.uses.rest", { count: rest }) : t("content.uses.restOpen")}</li> : null}
      </ul>
      {hidden}
      {required.length > 0 && (refused || request) ? <p>{t(request ? "content.uses.required.request" : `content.uses.required.${act}`, { names })}</p> : null}
      {happens && live && users.some((u) => u.optional) ? <p>{t(request ? "content.uses.goes.request" : "content.uses.goes")}</p> : null}
      {happens && live && users.some((u) => u.link) ? <p>{t(request ? "content.uses.links.request" : "content.uses.links")}</p> : null}
      {happens && users.some((u) => u.drafted) && (act === "delete" || live) ? <p>{t(`content.uses.drafts.${act}`)}</p> : null}
    </Notice>
  );
}
