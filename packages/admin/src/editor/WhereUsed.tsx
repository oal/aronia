// Where an asset is used (docs/spec/13-admin.md#assets): the entries that reference it as the form's layer has them
// (entries.whereUsed with the changeset, 20 references a page, "Show more" on the cursor), each entry once with its
// title, type, status and the fields it uses it in (its row in the form's locale, or for an asset
// without locales the one it was opened in or the site's default, else an invariant one), linked to
// its form. The core decides what the layer sees (other changesets' drafts and deleted entries are left out).
import { useInfiniteQuery } from "@tanstack/react-query";
import { Link } from "@tanstack/react-router";
import { useApp } from "../app.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { Button, EntryStatusBadge } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { fieldLabel, typeLabel, type FormModel } from "../model/form.js";
import { usesByEntry } from "../model/uses.js";
import type { EditorTarget } from "./session.js";

interface UseRow {
  id: string;
  type: string;
  title: string | null;
  status: string;
  locale: string | null;
  url: string | null;
  fields: string[];
}

export function WhereUsedPanel({ target, usesLocale = null, model }: { target: EditorTarget; /** The locale wanted for an entry without locales of its own. */ usesLocale?: string | null; model: FormModel }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const query = useInfiniteQuery({
    queryKey: ["where-used", target.entry, target.changeset],
    queryFn: ({ pageParam }) =>
      api.call("entries.whereUsed", { entry: target.entry, limit: 20, ...(target.changeset ? { changeset: target.changeset } : {}), ...(pageParam ? { cursor: pageParam } : {}) }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.next ?? null,
  });
  // Each referring entry once, in the order the pages give them, as the form's locale has it (the core answers a row per
  // referring locale), with the fields it uses the asset in (from every row).
  const items = query.data?.pages.flatMap((p) => p.items) ?? [];
  const fields = new Map<string, string[]>();
  for (const item of items) {
    const type = item.summary?.type ?? item.from.type;
    const top = item.path.split(/[.[]/)[0] ?? item.path;
    const field = model.types.get(type)?.fields.find((f) => f.key === top);
    const label = field ? fieldLabel(model, { type }, field) : top;
    const labels = fields.get(item.from.id) ?? [];
    if (!labels.includes(label)) labels.push(label);
    fields.set(item.from.id, labels);
  }
  const rows = new Map<string, UseRow>();
  for (const [id, item] of usesByEntry(items, target.locale ?? usesLocale)) {
    rows.set(id, {
      id,
      type: item.summary?.type ?? item.from.type,
      title: item.summary?.title ?? item.from.sys.title,
      status: item.summary?.status ?? (item.published ? "published" : "unpublished"),
      locale: item.summary?.locale ?? item.locale,
      url: item.summary?.url ?? item.from.sys.url,
      fields: fields.get(id) ?? [],
    });
  }
  const list = [...rows.values()];
  return (
    <section className="panel where-used" aria-labelledby="where-used-title" data-testid="where-used">
      <header className="panel-header">
        <h2 id="where-used-title" className="panel-title">
          {t("whereUsed.title")}
        </h2>
        {list.length > 0 && !query.hasNextPage ? <span className="panel-count">{i18n.number(list.length)}</span> : null}
      </header>
      <div className="panel-body">
        {query.isPending ? <Loading label={t("common.loading")} /> : null}
        {query.isError ? <ProblemNotice error={query.error} /> : null}
        {query.isSuccess && list.length === 0 ? <p className="muted">{target.changeset ? t("whereUsed.noneChangeset") : t("whereUsed.none")}</p> : null}
        {list.length > 0 ? (
          <ul className="where-used-list">
            {list.map((row) => (
              <li key={row.id} className="where-used-item">
                <Link
                  to="/entries/$id"
                  params={{ id: row.id }}
                  search={{ ...(row.locale ? { locale: row.locale } : {}), ...(target.changeset ? { changeset: target.changeset } : {}) }}
                  className="where-used-link"
                >
                  {row.title ?? t("entry.untitled")}
                </Link>
                <span className="where-used-meta">
                  <span className="chip">{typeLabel(model, row.type)}</span>
                  <EntryStatusBadge status={row.status} />
                  {row.url ? <span className="mono muted">{row.url}</span> : null}
                </span>
                <span className="muted where-used-fields">{t("whereUsed.in", { fields: i18n.list(row.fields) })}</span>
              </li>
            ))}
          </ul>
        ) : null}
        {query.hasNextPage ? (
          <Button size="sm" onPress={() => void query.fetchNextPage()} isDisabled={query.isFetchingNextPage}>
            {query.isFetchingNextPage ? t("common.loading") : t("whereUsed.more")}
          </Button>
        ) : null}
      </div>
    </section>
  );
}
