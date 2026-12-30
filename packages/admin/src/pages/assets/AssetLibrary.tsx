// The media library (docs/spec/13-admin.md#assets): the model's asset entries in the tab's layer (entries.find over
// the asset types, a page of 48 at a time with the cursor), as a grid of thumbnails or a list on the stage, with the
// search and the filters in the panel and all of it in the address. Thumbnails come through the Authoring API
// (uploads.file), so drafts' files show. Files dragged onto it (or chosen with Upload in the bar) become asset entries
// where the tab's edits go, each with its progress and the core's reason when it refuses one. Opening an asset shows its
// file. A field's picker (editor/AssetPicker.tsx) is the same list, whose assets are chosen instead of opened.
import { keepPreviousData, useInfiniteQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate } from "@tanstack/react-router";
import { useContext, useRef, useState, type DragEvent, type KeyboardEvent, type ReactNode } from "react";
import { ToggleButton, ToggleButtonGroup } from "react-aria-components";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { mayRun, useAccess, useSite, useApp, useWorkingIn } from "../../app.js";
import { AddToChangesetButton, SharedOnlyChip, sharedOnly } from "../../components/sharedDraft.js";
import { AssetThumb } from "../../components/assets.js";
import { BarSlot, ShellContext } from "../../components/frame.js";
import { Icon } from "../../components/icons.js";
import { ListFiltersButton, ListPanel, NothingMatches, PanelChoice, PanelSearch } from "../../components/ListPanel.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Button, CheckboxField, EmptyState, EntryStatusBadge, Notice, PageHeader, RelativeTime, SelectField, type Option } from "../../components/ui.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import { assetTypes, fileFormat, sizeText, type MediaKind } from "../../model/assets.js";
import type { CreationPlace } from "../../model/create.js";
import { typeLabel, type FormModel } from "../../model/form.js";
import { actorName } from "../../model/review.js";
import { ownRequirements, restricted } from "../../model/visibility.js";
import { RestrictedBadge, RestrictedMark } from "../../editor/VisibilityPanel.js";
import { useContentModel, useSiteLocale } from "../content/ContentLayout.js";
import { EntryActionDialog } from "../content/EntryActions.js";
import { useListCount } from "../content/EntryList.js";
import { assetFindInput, type AssetSearch, type AssetStatus } from "./search.js";
import { UploadList, useUploadLeaveCheck, useUploadQueue } from "./uploads.js";

/** An asset as the library lists it. */
export type AssetRow = AuthoringResult<"entries.find">["items"][number];

/** An asset made of an uploaded file. */
export interface UploadedAsset {
  id: string;
  type: string;
  title: string | null;
}

/** An asset's own button in a picker: a press chooses it, and never takes the choice back. */
function choosing(choice: AssetChoice, item: AssetRow) {
  const chosen = choice.chosen === item.id;
  return {
    type: "button" as const,
    "aria-pressed": chosen,
    onClick: () => choice.onChoose(item),
    onDoubleClick: () => choice.onTake(item),
    onKeyDown: (event: KeyboardEvent) => {
      if (event.key !== "Enter" || !chosen) return;
      event.preventDefault();
      if (!event.repeat) choice.onTake(item);
    },
  };
}

/** What makes the library a picker: its assets are chosen, not opened. */
export interface AssetChoice {
  /** The chosen asset's id. */
  chosen: string | null;
  onChoose: (asset: AssetRow) => void;
  /** A double press, or Enter on the chosen one: it is used at once. */
  onTake: (asset: AssetRow) => void;
  /** Nothing can be used now. */
  blocked: boolean;
  /** A file uploaded here became an asset; `alone` when it was the only one. */
  onUploaded: (asset: UploadedAsset, alone: boolean) => void;
  onUse: (asset: UploadedAsset) => void;
}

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
  return <Library model={model} search={search} />;
}

/** Whether a drag carries files (not text or a link dragged from the page). */
function hasFiles(event: DragEvent): boolean {
  return Array.from(event.dataTransfer?.types ?? []).includes("Files");
}

function Library({ model, search }: { model: FormModel; search: AssetSearch }) {
  const { t } = useI18n();
  const navigate = useNavigate();
  const { changeset, checking } = useWorkingIn();
  const locale = useSiteLocale();
  const { site, allSites } = useSite();
  const upload = useMayUpload();
  return (
    <AssetList
      model={model}
      types={assetTypes(model).map((type) => type.key)}
      lede={changeset ? t("assets.ledeChangeset") : upload ? t("assets.lede") : t("assets.ledeRead")}
      search={search}
      onSearch={(next) => void navigate({ to: "/assets", search: next, replace: true })}
      place={{ from: "typeList", site: allSites ? null : site, locale }}
      changeset={changeset}
      ready={!checking}
    />
  );
}

function useMayUpload(): boolean {
  const access = useAccess();
  return mayRun(access.data, "uploads.create") && mayRun(access.data, "entries.create");
}

/** How many filters are set. */
const activeFilters = (search: AssetSearch) => [search.q, search.type, search.media, search.status, search.mine, search.deleted].filter((f) => f !== undefined).length;

/** The assets of `types` on the stage, their filters in the panel and Upload in the bar. */
export function AssetList({
  model,
  types,
  lede,
  search,
  onSearch: set,
  place,
  changeset,
  ready = true,
  choice,
}: {
  model: FormModel;
  /** The asset types listed, and uploaded to (type keys). */
  types: readonly string[];
  lede?: ReactNode;
  search: AssetSearch;
  onSearch: (next: AssetSearch) => void;
  /** Where the files are uploaded from (creationTarget's rule). */
  place: CreationPlace;
  changeset: string | null;
  /** The layer is known. */
  ready?: boolean;
  choice?: AssetChoice;
}) {
  const { t } = useI18n();
  const { api } = useApp();
  const access = useAccess();
  const queryClient = useQueryClient();
  const count = useListCount();
  const { panel } = useContext(ShellContext);
  const input = assetFindInput(types, changeset, search);
  const query = useInfiniteQuery({
    queryKey: ["assets", input],
    enabled: ready,
    queryFn: ({ pageParam }) => api.call("entries.find", { ...input, limit: PAGE, ...(pageParam ? { cursor: pageParam } : {}) }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.next ?? null,
    placeholderData: keepPreviousData,
  });
  const canUpload = useMayUpload();
  const added = useRef(0);
  const queue = useUploadQueue({
    model,
    candidates: search.type && types.includes(search.type) ? [search.type] : types,
    place,
    changeset,
    onCreated: (asset) => {
      void queryClient.invalidateQueries({ queryKey: ["assets"] });
      choice?.onUploaded(asset, added.current === 1);
    },
  });
  const upload = (files: readonly File[]) => {
    // Alone is alone among those still on their way: what finished before doesn't count.
    added.current = (queue.busy ? added.current : 0) + files.length;
    queue.add(files);
  };
  const leaving = useUploadLeaveCheck(queue.busy && !choice, queue.cancel);
  const fileInput = useRef<HTMLInputElement>(null);
  const [dragging, setDragging] = useState(false);
  const depth = useRef(0);
  const [restoring, setRestoring] = useState<{ id: string; title: string } | null>(null);

  const items = query.data?.pages.flatMap((p) => p.items) ?? [];
  const active = activeFilters(search);
  const view = search.view ?? "grid";
  const clear = () => set(search.view ? { view: search.view } : {});
  // Without a connection the search waits, and what the last one found is no answer to this one.
  const lost = query.fetchStatus === "paused" && (query.isPending || query.isPlaceholderData);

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
    upload(Array.from(event.dataTransfer.files));
  };

  const typeOptions: Option<string>[] = [{ id: "any", label: t("assets.filter.anyType") }, ...types.map((key) => ({ id: key, label: typeLabel(model, key) }))];
  const mediaOptions: Option<MediaKind | "any">[] = [
    { id: "any", label: t("assets.filter.anyMedia") },
    { id: "image", label: t("assets.media.image") },
    { id: "video", label: t("assets.media.video") },
    { id: "audio", label: t("assets.media.audio") },
    { id: "document", label: t("assets.media.document") },
  ];
  const statusOptions: Option<AssetStatus | "any" | "deleted">[] = [
    { id: "any", label: t("content.filter.anyStatus") },
    { id: "draft", label: t("content.filter.draft") },
    { id: "published", label: t("status.published") },
    { id: "changed", label: t("status.changed") },
    // A deleted asset can't be chosen.
    ...(choice ? [] : [{ id: "deleted" as const, label: t("content.filter.deleted") }]),
  ];
  const onlyImages = types.every((key) => model.types.get(key)?.assetKind === "image");
  const shows: Shows = {
    model,
    changeset,
    choice,
    onAdd: !choice && mayRun(access.data, "changesets.addEntry"),
    onRestore: mayRun(access.data, "entries.restore") ? (item) => setRestoring({ id: item.id, title: titleOf(item) ?? t("entry.untitled") }) : null,
  };

  return (
    <div className="asset-library" data-dragging={dragging ? "" : undefined} onDragEnter={onDragEnter} onDragOver={onDragOver} onDragLeave={onDragLeave} onDrop={onDrop} data-testid="asset-library">
      <PageHeader
        title={t("assets.title")}
        lede={lede}
        actions={
          <>
            <ListFiltersButton active={active} />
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
          </>
        }
      />
      <ListPanel
        name={t("assets.title")}
        active={active}
        onClear={clear}
        count={query.isSuccess && !query.isPlaceholderData ? count(items.length, query.hasNextPage) : null}
        alone={choice !== undefined}
      >
        <PanelSearch label={t("assets.search")} value={search.q ?? ""} onChange={(q) => set({ ...search, q: q || undefined })} testId="asset-search" />
        {choice && onlyImages ? null : (
          <PanelChoice label={t("assets.filter.media")} value={search.media ?? "any"} options={mediaOptions} onChange={(media) => set({ ...search, media: media === "any" ? undefined : media })} />
        )}
        {types.length > 1 ? (
          <SelectField label={t("assets.filter.type")} value={search.type ?? "any"} options={typeOptions} onChange={(type) => set({ ...search, type: type === "any" ? undefined : type })} />
        ) : null}
        <SelectField
          label={t("content.filter.status")}
          value={search.deleted ? "deleted" : (search.status ?? "any")}
          options={statusOptions}
          onChange={(status) => set({ ...search, deleted: status === "deleted" ? true : undefined, status: status === "any" || status === "deleted" ? undefined : status })}
        />
        <CheckboxField isSelected={search.mine === true} onChange={(on) => set({ ...search, mine: on ? true : undefined })}>
          {t("content.filter.mine")}
        </CheckboxField>
      </ListPanel>
      {canUpload ? (
        <BarSlot place="action">
          <Button
            variant={choice ? "secondary" : "primary"}
            icon="upload"
            onPress={() => {
              panel.picked();
              fileInput.current?.click();
            }}
            data-testid="asset-upload"
          >
            <span className="bar-long">{t("assets.upload.button")}</span>
            <span className="bar-short" aria-hidden="true">
              {t("picker.upload")}
            </span>
          </Button>
          <input
            ref={fileInput}
            type="file"
            multiple
            hidden
            tabIndex={-1}
            aria-hidden="true"
            data-testid="asset-file-input"
            {...(choice && onlyImages ? { accept: "image/*" } : {})}
            onChange={(e) => {
              const files = Array.from(e.target.files ?? []);
              e.target.value = "";
              upload(files);
            }}
          />
        </BarSlot>
      ) : null}
      <UploadList
        items={queue.items}
        busy={queue.busy}
        onClear={queue.clear}
        onCancel={queue.cancel}
        onAnswer={queue.answer}
        renderDone={(item) =>
          !item.entry ? null : choice ? (
            <Button size="sm" isDisabled={choice.blocked} onPress={() => choice.onUse({ ...item.entry!, title: item.entry!.title ?? item.name })}>
              {t("picker.choose")}
            </Button>
          ) : (
            <Link to="/entries/$id" params={{ id: item.entry.id }} search={changeset ? { changeset } : {}} className="text-link">
              {t("assets.upload.open")}
            </Link>
          )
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
      {lost ? (
        <Notice tone="warning" role="status" title={t("editor.save.offline")} testId="assets-offline">
          <p>{t("assets.offline")}</p>
        </Notice>
      ) : query.isPending || (query.isPlaceholderData && query.failureCount > 0) ? (
        <Loading label={t("common.loading")} />
      ) : query.isError ? (
        <ProblemNotice error={query.error} />
      ) : items.length === 0 ? (
        <div className="card">
          {active > 0 ? (
            <NothingMatches icon="image" title={t("assets.emptyFiltered")} onClear={clear} text={choice ? undefined : search.q} />
          ) : (
            <EmptyState icon="image" title={t("assets.empty")}>
              {canUpload ? t("assets.emptyHint") : null}
            </EmptyState>
          )}
        </div>
      ) : view === "grid" ? (
        <ul className="asset-grid" aria-label={t("assets.title")} aria-busy={query.isPlaceholderData} data-testid="asset-grid">
          {items.map((item) => (
            <li key={item.id} className="asset-cell">
              <AssetCard item={item} {...shows} />
            </li>
          ))}
        </ul>
      ) : (
        <AssetTable items={items} {...shows} />
      )}
      {query.hasNextPage && !lost ? (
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
        changeset={changeset}
        onClose={() => setRestoring(null)}
        onDone={() => void query.refetch()}
      />
      {leaving}
    </div>
  );
}

/** What a card and a row need besides their asset. */
interface Shows {
  model: FormModel;
  changeset: string | null;
  choice: AssetChoice | undefined;
  onRestore: ((item: AssetRow) => void) | null;
  onAdd: boolean;
}

/** An asset that exists only as a draft outside the changeset: choosing it adds it there first. */
function AddsFirst({ item, changeset }: { item: AssetRow; changeset: string | null }) {
  const { t } = useI18n();
  return sharedOnly(item, changeset) ? <span className="muted picker-adds">{t("shared.addThenChoose")}</span> : null;
}

/** An asset's name: its title (an image's alt text), else its file's name. */
export function titleOf(item: AssetRow): string | null {
  return item.title ?? item.asset?.name ?? null;
}

/** The file's facts in a line: its media type's kind, dimensions and size. */
function useFacts() {
  const i18n = useI18n();
  return (item: AssetRow) =>
    [item.asset?.width && item.asset.height ? `${i18n.number(item.asset.width)} × ${i18n.number(item.asset.height)}` : null, item.asset?.size != null ? sizeText(item.asset.size, i18n.number) : null]
      .filter((part): part is string => part !== null)
      .join(" · ");
}

function AssetCard({ item, model, changeset, choice, onRestore, onAdd }: Shows & { item: AssetRow }) {
  const { t } = useI18n();
  const facts = useFacts()(item);
  const title = titleOf(item);
  const body = (
    <>
      <AssetThumb file={item.asset ?? null} alt="" />
      <span className="asset-card-text">
        <span className="asset-card-title">{title ?? t("entry.untitled")}</span>
        <span className="asset-card-facts">
          <span className="asset-card-type">{fileFormat(item.asset?.mediaType, item.asset?.name) ?? typeLabel(model, item.type)}</span>
          {facts ? <span>{facts}</span> : null}
        </span>
        <span className="asset-card-meta">
          {item.deleted ? <span className="chip">{t("content.list.deleted")}</span> : <EntryStatusBadge status={item.status} />}
          {sharedOnly(item, changeset) ? <SharedOnlyChip /> : null}
          {choice ? <AddsFirst item={item} changeset={changeset} /> : null}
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
          <Button size="sm" icon="restore" className="asset-card-action" onPress={() => onRestore(item)}>
            {t("content.action.restore")}
          </Button>
        ) : null}
      </div>
    );
  }
  if (choice) {
    return (
      <button {...choosing(choice, item)} className="asset-card" data-testid="asset-card">
        {body}
      </button>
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
function AssetRestricted({ item, model }: { item: AssetRow; model: FormModel }) {
  const requirements = ownRequirements(item.visibility, item.type, model);
  return restricted(requirements) ? <RestrictedBadge requirements={requirements} model={model} /> : null;
}

function AssetTable({ items, model, changeset, choice, onRestore, onAdd }: Shows & { items: readonly AssetRow[] }) {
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
            <tr key={item.id} data-deleted={item.deleted ? "" : undefined} data-chosen={choice?.chosen === item.id ? "" : undefined}>
              <td data-label={t("content.col.title")}>
                <span className="asset-row-title">
                  <AssetThumb file={item.asset ?? null} alt="" width={256} className="asset-thumb-small" />
                  {restricted(ownRequirements(item.visibility, item.type, model)) ? <RestrictedMark requirements={ownRequirements(item.visibility, item.type, model)} model={model} testId="asset-restricted" /> : null}
                  {item.deleted ? (
                    <span className="cell-title">{titleOf(item) ?? t("entry.untitled")}</span>
                  ) : choice ? (
                    <button {...choosing(choice, item)} className="cell-title asset-row-choice">
                      {titleOf(item) ?? t("entry.untitled")}
                    </button>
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
                {choice ? <AddsFirst item={item} changeset={changeset} /> : null}
                {onAdd && changeset && sharedOnly(item, changeset) ? <AddToChangesetButton entry={item.id} changeset={changeset} title={titleOf(item) ?? t("entry.untitled")} /> : null}
              </td>
              <td data-label={t("assets.col.file")} className="cell-muted">
                <span>{item.asset?.name ?? "—"}</span>
                <span className="cell-detail">{fileFormat(item.asset?.mediaType, item.asset?.name) ?? typeLabel(model, item.type)}</span>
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
