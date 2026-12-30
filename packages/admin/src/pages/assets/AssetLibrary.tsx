// The media library (docs/spec/13-admin.md#assets): the model's asset entries in the tab's layer (entries.find over
// the asset types, a page of 48 at a time with the cursor), as a grid of thumbnails or a list, filtered by asset type,
// media type, status, edited by me and deleted, and searched by title (an image's alt text is its title), all in the
// address. Thumbnails come through the Authoring API (uploads.file), so drafts' files show. Files dragged onto the page
// (or chosen with Upload files) become asset entries where the tab's edits go, each with its progress and the core's
// reason when it refuses one. Opening an asset opens its entry form.
import { useInfiniteQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useEffect, useId, useRef, useState, type DragEvent } from "react";
import { Button as AriaButton, ToggleButton, ToggleButtonGroup } from "react-aria-components";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { mayRun, useAccess, useSite, useApp, useWorkingIn } from "../../app.js";
import { AddToChangesetButton, SharedOnlyChip, sharedOnly } from "../../components/sharedDraft.js";
import { AssetThumb } from "../../components/assets.js";
import { Icon } from "../../components/icons.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Button, CheckboxField, EmptyState, EntryStatusBadge, PageHeader, RelativeTime, SelectField, type Option } from "../../components/ui.js";
import { useLayerFor } from "../../components/WorkingIn.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import { assetTypes, sizeText, type MediaKind } from "../../model/assets.js";
import { typeLabel, type FormModel } from "../../model/form.js";
import { actorName } from "../../model/review.js";
import { ownRequirements, restricted } from "../../model/visibility.js";
import { RestrictedBadge, RestrictedMark } from "../../editor/VisibilityPanel.js";
import { useContentModel, useSiteLocale } from "../content/ContentLayout.js";
import { EntryActionDialog } from "../content/EntryActions.js";
import { assetFindInput, type AssetSearch, type AssetStatus } from "./search.js";
import { UploadList, useUploadLeaveCheck, useUploadQueue } from "./uploads.js";

type Row = AuthoringResult<"entries.find">["items"][number];

const PAGE = 48;

export function AssetLibraryPage({ search }: { search: AssetSearch }) {
  const { t } = useI18n();
  const { model, error } = useContentModel();
  useDocumentTitle(t("assets.title"));
  if (error) return <ProblemNotice error={error} />;
  if (!model) return <Loading label={t("common.loading")} />;
  const types = assetTypes(model);
  if (types.length === 0) {
    return (
      <>
        <PageHeader title={t("assets.title")} />
        <div className="card">
          <EmptyState icon="image" title={t("assets.noTypes")} />
        </div>
      </>
    );
  }
  return <AssetLibrary model={model} search={search} />;
}

/** Whether a drag carries files (not text or a link dragged from the page). */
function hasFiles(event: DragEvent): boolean {
  return Array.from(event.dataTransfer?.types ?? []).includes("Files");
}

function AssetLibrary({ model, search }: { model: FormModel; search: AssetSearch }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const { changeset, checking } = useWorkingIn();
  const locale = useSiteLocale();
  const layerFor = useLayerFor();
  const { site, allSites } = useSite();
  const types = assetTypes(model).map((type) => type.key);
  const input = assetFindInput(types, changeset, search);
  const query = useInfiniteQuery({
    queryKey: ["assets", input],
    enabled: !checking,
    queryFn: ({ pageParam }) => api.call("entries.find", { ...input, limit: PAGE, ...(pageParam ? { cursor: pageParam } : {}) }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.next ?? null,
  });
  const set = (next: AssetSearch) => void navigate({ to: "/assets", search: next, replace: true });
  const canUpload = mayRun(access.data, "uploads.create") && mayRun(access.data, "entries.create");
  const queue = useUploadQueue({
    model,
    candidates: search.type && types.includes(search.type) ? [search.type] : types,
    place: { from: "typeList", site: allSites ? null : site, locale },
    changeset: layerFor(changeset, null),
    onCreated: () => void queryClient.invalidateQueries({ queryKey: ["assets"] }),
  });
  const leaving = useUploadLeaveCheck(queue.busy, queue.cancel);
  const fileInput = useRef<HTMLInputElement>(null);
  const [dragging, setDragging] = useState(false);
  const depth = useRef(0);
  const [filtersOpen, setFiltersOpen] = useState(false);
  const [restoring, setRestoring] = useState<{ id: string; title: string } | null>(null);
  const [text, setText] = useState(search.q ?? "");
  const searchId = useId();
  // The search box writes the address a moment after typing stops.
  useEffect(() => {
    const trimmed = text.trim();
    if (trimmed === (search.q ?? "")) return;
    const timer = setTimeout(() => set({ ...search, q: trimmed.length > 0 ? trimmed : undefined }), 300);
    return () => clearTimeout(timer);
    // Only the typed text starts it; the rest of the address is read when it fires.
  }, [text]);

  const items = query.data?.pages.flatMap((p) => p.items) ?? [];
  const active = [search.type, search.media, search.status, search.mine, search.deleted].filter((f) => f !== undefined).length;
  const view = search.view ?? "grid";

  const onDragEnter = (event: DragEvent) => {
    if (!canUpload || !hasFiles(event)) return;
    event.preventDefault();
    depth.current++;
    setDragging(true);
  };
  const onDragOver = (event: DragEvent) => {
    if (!canUpload || !hasFiles(event)) return;
    event.preventDefault();
    event.dataTransfer.dropEffect = "copy";
  };
  const onDragLeave = (event: DragEvent) => {
    if (!canUpload || !hasFiles(event)) return;
    depth.current = Math.max(0, depth.current - 1);
    if (depth.current === 0) setDragging(false);
  };
  const onDrop = (event: DragEvent) => {
    if (!canUpload) return;
    event.preventDefault();
    depth.current = 0;
    setDragging(false);
    queue.add(Array.from(event.dataTransfer.files));
  };

  const typeOptions: Option<string>[] = [{ id: "any", label: t("assets.filter.anyType") }, ...types.map((key) => ({ id: key, label: typeLabel(model, key) }))];
  const mediaOptions: Option<string>[] = [
    { id: "any", label: t("assets.filter.anyMedia") },
    { id: "image", label: t("assets.media.image") },
    { id: "video", label: t("assets.media.video") },
    { id: "audio", label: t("assets.media.audio") },
    { id: "document", label: t("assets.media.document") },
  ];
  const statusOptions: Option<string>[] = [
    { id: "any", label: t("content.filter.anyStatus") },
    { id: "draft", label: t("content.filter.draft") },
    { id: "published", label: t("status.published") },
    { id: "changed", label: t("status.changed") },
  ];

  return (
    <div className="asset-library" data-dragging={dragging ? "" : undefined} onDragEnter={onDragEnter} onDragOver={onDragOver} onDragLeave={onDragLeave} onDrop={onDrop} data-testid="asset-library">
      <PageHeader
        title={t("assets.title")}
        lede={changeset ? t("assets.ledeChangeset") : canUpload ? t("assets.lede") : t("assets.ledeRead")}
        actions={
          canUpload ? (
            <>
              <Button variant="primary" icon="upload" onPress={() => fileInput.current?.click()} data-testid="asset-upload">
                {t("assets.upload.button")}
              </Button>
              <input
                ref={fileInput}
                type="file"
                multiple
                hidden
                tabIndex={-1}
                aria-hidden="true"
                data-testid="asset-file-input"
                onChange={(e) => {
                  const files = Array.from(e.target.files ?? []);
                  e.target.value = "";
                  queue.add(files);
                }}
              />
            </>
          ) : null
        }
      />
      <div className="asset-toolbar">
        <div className="field asset-search">
          <label className="field-label visually-hidden" htmlFor={searchId}>
            {t("assets.search")}
          </label>
          <span className="search-input">
            <Icon name="search" />
            <input id={searchId} className="input" type="search" value={text} placeholder={t("assets.searchPlaceholder")} onChange={(e) => setText(e.target.value)} data-testid="asset-search" />
          </span>
        </div>
        <AriaButton className="filters-toggle" aria-expanded={filtersOpen} aria-controls="asset-filters" onPress={() => setFiltersOpen((open) => !open)}>
          <Icon name="filter" />
          <span>{t("changesets.filters")}</span>
          {active > 0 ? (
            <span className="filters-count">
              <span aria-hidden="true">{active}</span>
              <span className="visually-hidden">{t("changesets.filtersActive", { count: active })}</span>
            </span>
          ) : null}
          <Icon name="chevronDown" className="filters-chevron" />
        </AriaButton>
        <ToggleButtonGroup
          className="view-toggle"
          aria-label={t("assets.view")}
          selectionMode="single"
          disallowEmptySelection
          selectedKeys={[view]}
          onSelectionChange={(keys) => {
            const next = [...keys][0];
            set({ ...search, view: next === "list" ? "list" : undefined });
          }}
        >
          <ToggleButton id="grid" className="view-toggle-button" aria-label={t("assets.view.grid")}>
            <Icon name="grid" />
          </ToggleButton>
          <ToggleButton id="list" className="view-toggle-button" aria-label={t("assets.view.list")}>
            <Icon name="list" />
          </ToggleButton>
        </ToggleButtonGroup>
      </div>
      <div id="asset-filters" className="filters asset-filters" role="group" aria-label={t("changesets.filters")} data-open={filtersOpen ? "" : undefined}>
        {types.length > 1 ? (
          <SelectField label={t("assets.filter.type")} value={search.type ?? "any"} options={typeOptions} onChange={(type) => set({ ...search, type: type === "any" ? undefined : type })} />
        ) : null}
        <SelectField label={t("assets.filter.media")} value={search.media ?? "any"} options={mediaOptions} onChange={(media) => set({ ...search, media: media === "any" ? undefined : (media as MediaKind) })} />
        <SelectField
          label={t("content.filter.status")}
          value={search.deleted ? "any" : (search.status ?? "any")}
          options={statusOptions}
          isDisabled={search.deleted === true}
          onChange={(status) => set({ ...search, status: status === "any" ? undefined : (status as AssetStatus) })}
        />
        <div className="filters-checks">
          <CheckboxField isSelected={search.mine === true} onChange={(on) => set({ ...search, mine: on ? true : undefined })}>
            {t("content.filter.mine")}
          </CheckboxField>
          <CheckboxField isSelected={search.deleted === true} onChange={(on) => set({ ...search, deleted: on ? true : undefined, ...(on ? { status: undefined } : {}) })}>
            {t("assets.filter.deleted")}
          </CheckboxField>
        </div>
        {active > 0 ? (
          <Button variant="quiet" size="sm" className="filters-clear" onPress={() => set({ ...(search.view ? { view: search.view } : {}), ...(search.q ? { q: search.q } : {}) })}>
            {t("changesets.clearFilters")}
          </Button>
        ) : null}
      </div>
      <UploadList
        items={queue.items}
        busy={queue.busy}
        onClear={queue.clear}
        onCancel={queue.cancel}
        onAnswer={queue.answer}
        renderDone={(item) =>
          item.entry ? (
            <Link to="/entries/$id" params={{ id: item.entry.id }} search={changeset ? { changeset } : {}} className="text-link">
              {t("assets.upload.open")}
            </Link>
          ) : null
        }
      />
      <div className="visually-hidden" role="status" aria-live="polite" data-testid="upload-announcer">
        {queue.announcement}
      </div>
      {dragging ? (
        <div className="drop-overlay" aria-hidden="true">
          <div className="drop-overlay-label">
            <Icon name="upload" />
            <span>{t("assets.drop")}</span>
          </div>
        </div>
      ) : null}
      {query.isPending ? (
        <Loading label={t("common.loading")} />
      ) : query.isError ? (
        <ProblemNotice error={query.error} />
      ) : items.length === 0 ? (
        <div className="card">
          <EmptyState icon="image" title={active > 0 || search.q ? t("assets.emptyFiltered") : t("assets.empty")}>
            {canUpload && active === 0 && !search.q ? <p>{t("assets.emptyHint")}</p> : null}
          </EmptyState>
        </div>
      ) : view === "grid" ? (
        <ul className="asset-grid" aria-label={t("assets.title")} data-testid="asset-grid">
          {items.map((item) => (
            <li key={item.id} className="asset-cell">
              <AssetCard item={item} model={model} changeset={changeset} onAdd={mayRun(access.data, "changesets.addEntry")} onRestore={mayRun(access.data, "entries.restore") ? () => setRestoring({ id: item.id, title: titleOf(item) ?? t("entry.untitled") }) : null} />
            </li>
          ))}
        </ul>
      ) : (
        <AssetTable items={items} model={model} changeset={changeset} onAdd={mayRun(access.data, "changesets.addEntry")} onRestore={mayRun(access.data, "entries.restore") ? (item) => setRestoring({ id: item.id, title: titleOf(item) ?? t("entry.untitled") }) : null} />
      )}
      {query.hasNextPage ? (
        <div className="load-more">
          <Button onPress={() => void query.fetchNextPage()} isDisabled={query.isFetchingNextPage}>
            {query.isFetchingNextPage ? t("common.loading") : t("assets.more")}
          </Button>
        </div>
      ) : null}
      <EntryActionDialog
        action={restoring ? "restore" : null}
        entry={restoring?.id ?? ""}
        title={restoring?.title ?? ""}
        changeset={layerFor(changeset, restoring?.id ?? null)}
        onClose={() => setRestoring(null)}
        onDone={() => void query.refetch()}
      />
      {leaving}
    </div>
  );
}

/** An asset's name: its title (an image's alt text), else its file's name. */
function titleOf(item: Row): string | null {
  return item.title ?? item.asset?.name ?? null;
}

/** The file's facts in a line: its media type's kind, dimensions and size. */
function useFacts() {
  const i18n = useI18n();
  return (item: Row) =>
    [item.asset?.width && item.asset.height ? `${i18n.number(item.asset.width)} × ${i18n.number(item.asset.height)}` : null, item.asset?.size != null ? sizeText(item.asset.size, i18n.number) : null]
      .filter((part): part is string => part !== null)
      .join(" · ");
}

function AssetCard({ item, model, changeset, onRestore, onAdd }: { item: Row; model: FormModel; changeset: string | null; onRestore: (() => void) | null; onAdd: boolean }) {
  const { t } = useI18n();
  const facts = useFacts()(item);
  const title = titleOf(item);
  const body = (
    <>
      <AssetThumb file={item.asset ?? null} alt="" />
      <span className="asset-card-text">
        <span className="asset-card-title">{title ?? t("entry.untitled")}</span>
        <span className="asset-card-facts">
          <span className="asset-card-type">{item.asset?.mediaType ?? typeLabel(model, item.type)}</span>
          {facts ? <span>{facts}</span> : null}
        </span>
        <span className="asset-card-meta">
          {item.deleted ? <span className="chip">{t("content.list.deleted")}</span> : <EntryStatusBadge status={item.status} />}
          {sharedOnly(item, changeset) ? <SharedOnlyChip /> : null}
          <AssetRestricted item={item} model={model} />
          <span className="muted">
            {item.lastEdit ? `${actorName(item.lastEdit.by, { t })}, ` : null}
            <RelativeTime value={item.lastEdit?.at ?? item.updatedAt} />
          </span>
        </span>
      </span>
    </>
  );
  if (item.deleted) {
    return (
      <div className="asset-card asset-card-deleted" data-testid="asset-card">
        {body}
        {onRestore ? (
          <Button size="sm" icon="restore" className="asset-card-action" onPress={onRestore}>
            {t("content.action.restore")}
          </Button>
        ) : null}
      </div>
    );
  }
  const card = (
    <Link to="/entries/$id" params={{ id: item.id }} search={{ ...(item.locale ? { locale: item.locale } : {}), ...(changeset ? { changeset } : {}) }} className="asset-card" data-testid="asset-card">
      {body}
    </Link>
  );
  // Only a shared draft, seen from a changeset: the card, and under it the way into the changeset.
  return onAdd && changeset && sharedOnly(item, changeset) ? (
    <div className="asset-card-stack">
      {card}
      <AddToChangesetButton entry={item.id} changeset={changeset} title={title ?? t("entry.untitled")} />
    </div>
  ) : (
    card
  );
}

/** A restricted asset's mark: its file is served only with a signed address (M20-C). */
function AssetRestricted({ item, model }: { item: Row; model: FormModel }) {
  const requirements = ownRequirements(item.visibility, item.type, model);
  return restricted(requirements) ? <RestrictedBadge requirements={requirements} model={model} /> : null;
}

function AssetTable({ items, model, changeset, onRestore, onAdd }: { items: readonly Row[]; model: FormModel; changeset: string | null; onRestore: ((item: Row) => void) | null; onAdd: boolean }) {
  const i18n = useI18n();
  const { t } = i18n;
  return (
    <div className="table-card">
      <table className="list asset-table" data-testid="asset-table">
        <caption className="visually-hidden">{t("assets.title")}</caption>
        <thead>
          <tr>
            <th scope="col">{t("content.col.title")}</th>
            <th scope="col">{t("assets.col.file")}</th>
            <th scope="col">{t("assets.col.dimensions")}</th>
            <th scope="col">{t("assets.col.size")}</th>
            <th scope="col">{t("content.col.status")}</th>
            <th scope="col">{t("content.col.edited")}</th>
          </tr>
        </thead>
        <tbody>
          {items.map((item) => (
            <tr key={item.id} data-deleted={item.deleted ? "" : undefined}>
              <td data-label={t("content.col.title")}>
                <span className="asset-row-title">
                  <AssetThumb file={item.asset ?? null} alt="" width={256} className="asset-thumb-small" />
                  {restricted(ownRequirements(item.visibility, item.type, model)) ? <RestrictedMark requirements={ownRequirements(item.visibility, item.type, model)} model={model} testId="asset-restricted" /> : null}
                  {item.deleted ? (
                    <span className="cell-title">{titleOf(item) ?? t("entry.untitled")}</span>
                  ) : (
                    <Link to="/entries/$id" params={{ id: item.id }} search={{ ...(item.locale ? { locale: item.locale } : {}), ...(changeset ? { changeset } : {}) }} className="cell-title">
                      {titleOf(item) ?? t("entry.untitled")}
                    </Link>
                  )}
                </span>
                {item.deleted && onRestore ? (
                  <Button size="sm" icon="restore" className="cell-action" onPress={() => onRestore(item)}>
                    {t("content.action.restore")}
                  </Button>
                ) : null}
                {sharedOnly(item, changeset) ? <SharedOnlyChip /> : null}
                {onAdd && changeset && sharedOnly(item, changeset) ? <AddToChangesetButton entry={item.id} changeset={changeset} title={titleOf(item) ?? t("entry.untitled")} /> : null}
              </td>
              <td data-label={t("assets.col.file")} className="cell-muted">
                <span>{item.asset?.name ?? "—"}</span>
                <span className="cell-detail">{item.asset?.mediaType ?? typeLabel(model, item.type)}</span>
              </td>
              <td data-label={t("assets.col.dimensions")} className="cell-muted">
                {item.asset?.width && item.asset.height ? `${i18n.number(item.asset.width)} × ${i18n.number(item.asset.height)}` : "—"}
              </td>
              <td data-label={t("assets.col.size")} className="cell-muted">
                {item.asset?.size != null ? sizeText(item.asset.size, i18n.number) : "—"}
              </td>
              <td data-label={t("content.col.status")}>{item.deleted ? <span className="chip">{t("content.list.deleted")}</span> : <EntryStatusBadge status={item.status} />}</td>
              <td data-label={t("content.col.edited")} className="cell-muted">
                {item.lastEdit ? <span>{actorName(item.lastEdit.by, { t })}</span> : null}
                <span className="cell-detail">
                  <RelativeTime value={item.lastEdit?.at ?? item.updatedAt} />
                </span>
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
