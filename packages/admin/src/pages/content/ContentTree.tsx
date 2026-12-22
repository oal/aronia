// The site's page tree (docs/spec/13-admin.md#content): sites.tree in the tab's layer, a level at a time, in React Aria's
// Tree (arrows, Home and End, type-ahead; Enter opens the page in the editor). Pages move by drag-and-drop or from the
// keyboard (Alt+Up and Alt+Down among siblings, Ctrl+X and Ctrl+V to cut and paste, Move to… in each row's menu, which
// Shift+F10 opens), always as one entries.move in the tab's layer; drops the manifest's tree rules don't allow aren't
// offered, and the core's refusals show. A published page's move in the shared draft shows the addresses it changes
// first (moveFlow). New child page, duplicate, unpublish and delete are in the row's menu; deleted
// pages are listed under a filter, with Restore.
import { useInfiniteQuery } from "@tanstack/react-query";
import { Link, useNavigate, useRouterState } from "@tanstack/react-router";
import { useCallback, useEffect, useMemo, useRef, useState, useSyncExternalStore, type KeyboardEvent, type ReactNode } from "react";
import { Button as AriaButton, Menu, MenuItem, MenuTrigger, Popover, Separator, Tree, TreeItem, TreeItemContent, useDragAndDrop, type Key } from "react-aria-components";
import { mayRun, useAccess, useApp, usePreviewTemplate, useWorkingIn } from "../../app.js";
import { Icon } from "../../components/icons.js";
import { SharedOnlyChip, sharedOnly, useAddToChangeset } from "../../components/sharedDraft.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Button, CheckboxField, EmptyState, Notice, PageHeader, RelativeTime } from "../../components/ui.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import { useBreadcrumbs } from "../../components/frame.js";
import { typeLabel, type FormModel } from "../../model/form.js";
import type { CreateScope, FixedParent } from "../../editor/CreateEntry.js";
import { EntryActionDialog, type EntryAction } from "./EntryActions.js";
import { MoveDialog, type Moved, type Moving } from "./MoveDialog.js";
import { MoveConfirmDialog, useMoveConfirmation, type MoveOutcome } from "./moveFlow.js";
import { NewEntryDialog } from "./NewEntry.js";
import { LeaseAvatars, LocaleStatuses } from "./parts.js";
import { canPlace, childTypesFor, mayPlace, moveInput, type Placed, type Placement } from "./rules.js";
import { TOP, TreeStore, type TreeNode } from "./treeStore.js";
import { RestrictedMark } from "../../editor/VisibilityPanel.js";
import { restricted } from "../../model/visibility.js";
import { fullScreenSearch, hereInAdmin } from "../../editor/preview/fullScreen.js";
import { sitePath } from "../../editor/preview/link.js";
import { limitedIn, rightsFor, writes, writesShared, type Rights } from "../../model/rights.js";

/** The tree page's address: `/admin/content?deleted=1` lists the deleted pages instead. */
export interface ContentSearch {
  deleted?: boolean | undefined;
}

export function readContentSearch(search: Record<string, unknown>): ContentSearch {
  return search["deleted"] === true || search["deleted"] === "1" || search["deleted"] === 1 ? { deleted: true } : {};
}

export function ContentTree({
  model,
  site,
  locale,
  search,
  initialExpanded,
  focusHeading = false,
}: {
  model: FormModel;
  site: string;
  locale: string | null;
  search: ContentSearch;
  /** Pages open from the start (a story's; the tree otherwise starts folded). */
  initialExpanded?: readonly string[] | undefined;
  /**
   * Focus the page's heading once it shows: reached by Open on the sites to choose from, where the path stays /content
   * (the shell's focus on a new page's heading follows paths only).
   */
  focusHeading?: boolean;
}) {
  const { t } = useI18n();
  const navigate = useNavigate();
  const page = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (!focusHeading) return;
    const heading = page.current?.querySelector<HTMLElement>("h1");
    if (!heading) return;
    if (!heading.hasAttribute("tabindex")) heading.setAttribute("tabindex", "-1");
    heading.focus();
  }, [focusHeading]);
  const { changeset, checking } = useWorkingIn();
  useDocumentTitle(t("content.tree.title"));
  useBreadcrumbs([{ label: t("nav.content"), to: "/content" }, { label: t("content.tree.title") }]);
  const access = useAccess();
  const scope: CreateScope = { model, site, changeset, locale };
  const [creating, setCreating] = useState(false);
  // The top level is outside every subtree: only types the actor changes anywhere (grant limits leave the rest out).
  const topTypes = childTypesFor(model, null, site).filter((ty) => writesShared(rightsFor(access.data, site, ty.key, null)));
  const deleted = search.deleted === true;
  return (
    <div className="content-tree-page" ref={page}>
      <PageHeader
        title={t("content.tree.title")}
        lede={changeset ? t("content.tree.ledeChangeset") : t("content.tree.lede")}
        actions={
          mayRun(access.data, "entries.create") && topTypes.length > 0 && !deleted ? (
            <Button variant="primary" icon="plus" onPress={() => setCreating(true)}>
              {t("content.tree.newTop")}
            </Button>
          ) : null
        }
      />
      {limitedIn(access.data, site) ? (
        <Notice tone="info" testId="tree-limited">
          <p>{t("content.tree.limited")}</p>
        </Notice>
      ) : null}
      <div className="content-toolbar">
        <CheckboxField isSelected={deleted} onChange={(on) => void navigate({ to: "/content", search: on ? { deleted: true } : {}, replace: true })}>
          {t("content.tree.showDeleted")}
        </CheckboxField>
      </div>
      {checking ? <Loading label={t("common.loading")} /> : deleted ? <DeletedPages model={model} site={site} changeset={changeset} /> : <PageTree key={`${site}|${changeset ?? ""}|${locale ?? ""}`} model={model} scope={{ site, changeset, locale }} initialExpanded={initialExpanded} />}
      <NewEntryDialog isOpen={creating} onClose={() => setCreating(false)} types={topTypes} scope={scope} parent={{ id: null, label: t("content.tree.topLevel") }} heading={t("content.tree.newTop")} />
    </div>
  );
}

/** What the row's menu or a shortcut asked for. */
type Pending = { kind: "action"; action: EntryAction; node: TreeNode } | { kind: "move"; node: TreeNode } | { kind: "child"; node: TreeNode };

function PageTree({ model, scope, initialExpanded }: { model: FormModel; scope: { site: string; changeset: string | null; locale: string | null }; initialExpanded?: readonly string[] | undefined }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const navigate = useNavigate();
  const access = useAccess();
  const [store] = useState(() => new TreeStore(api, scope));
  useSyncExternalStore(store.subscribe, store.getVersion, store.getVersion);
  const [expanded, setExpanded] = useState<Set<Key>>(() => new Set(initialExpanded ?? []));
  useEffect(() => {
    void store.load(TOP);
    for (const id of initialExpanded ?? []) void store.load(id);
    // The pages open from the start are read once, with the top level.
  }, [store]);
  const [cut, setCut] = useState<string | null>(null);
  const [menuFor, setMenuFor] = useState<string | null>(null);
  const [pending, setPending] = useState<Pending | null>(null);
  const [problem, setProblem] = useState<unknown>(null);
  const [announcement, setAnnouncement] = useState("");
  const [recorded, setRecorded] = useState<{ title: string; changeset: { id: string; title: string } } | null>(null);
  const flow = useMoveConfirmation();
  const adding = useAddToChangeset(scope.changeset);
  const treeRef = useRef<HTMLDivElement>(null);
  const focusAfter = useRef<string | null>(null);
  const mayMove = mayRun(access.data, "entries.move");
  const mayCreate = mayRun(access.data, "entries.create");
  // What the actor may do with each page where this view has it (the core's answer under grant limits, else access.mine's).
  const rightsOf = useCallback((n: { type: string; rights?: TreeNode["rights"] }) => rightsFor(access.data, scope.site, n.type, n.rights), [access.data, scope.site]);
  /** Whether a page can be moved: the move operation, and its place is the actor's to change. */
  const movable = useCallback((id: string) => {
    const n = store.node(id);
    return mayMove && n !== undefined && writesShared(rightsOf(n));
  }, [mayMove, store, rightsOf]);
  /**
   * Whether a placement is allowed, as the manifest's tree rules and the actor's limits hint: the page is the actor's to
   * move, and the new parent is a page it may change (or the page's type is its own anywhere). The core checks both ends.
   */
  const placeable = useCallback(
    (moving: Placed, placement: Placement): boolean => {
      if (!movable(moving.id) || !mayPlace(model, moving, placement, store.find)) return false;
      const parentId = placement.kind === "on" ? placement.target : (store.find(placement.target)?.parent ?? null);
      const anywhere = writesShared(rightsFor(access.data, scope.site, moving.type, null));
      if (anywhere) return true;
      const parent = parentId === null ? undefined : store.node(parentId);
      return parent !== undefined && writesShared(rightsOf(parent));
    },
    [movable, model, store, access.data, scope.site, rightsOf],
  );
  const titleOf = useCallback((n: { title: string | null } | undefined) => n?.title ?? t("entry.untitled"), [t]);

  const announce = (message: string) => {
    // A new string each time, so the same words twice are announced twice.
    setAnnouncement((current) => (current === message ? `${message} ` : message));
  };

  const focusRow = (id: string) => {
    focusAfter.current = id;
  };
  // After a change has rendered, focus goes to the page it was about (where it moved to).
  useEffect(() => {
    const id = focusAfter.current;
    if (id === null) return;
    const row = treeRef.current?.querySelector<HTMLElement>(`[role="row"][data-key="${CSS.escape(id)}"]`);
    if (row) {
      focusAfter.current = null;
      row.focus();
    }
  });

  const open = (node: TreeNode) =>
    void navigate({ to: "/entries/$id", params: { id: node.id }, search: { ...(node.locale ? { locale: node.locale } : {}), ...(scope.changeset ? { changeset: scope.changeset } : {}) } });
  // Preview (M22-A): the page full screen, in this view's layer and locale; Exit comes back to the tree.
  const template = usePreviewTemplate(scope.site, scope.locale);
  const here = useRouterState({ select: (s) => hereInAdmin(s.location.href) });
  const canPreview = template !== null && mayRun(access.data, "preview.createToken");
  const previewPage = (node: TreeNode) => {
    if (!node.url) return;
    void navigate({ to: "/preview", search: fullScreenSearch({ site: scope.site, changeset: scope.changeset, path: sitePath(node.url), locale: node.locale ?? scope.locale, from: here }) });
  };

  const expand = async (id: string) => {
    setExpanded((keys) => new Set(keys).add(id));
    await store.load(id);
  };

  const describe = (placement: Placement): string => {
    const target = titleOf(store.node(placement.target));
    if (placement.kind === "on") return t("content.tree.movedUnder", { target });
    return t(placement.kind === "before" ? "content.tree.movedBefore" : "content.tree.movedAfter", { target });
  };

  const move = async (id: string, placement: Placement) => {
    const node = store.node(id);
    if (!node) return;
    if (!placeable(store.find(id) ?? { id, type: node.type, parent: null }, placement)) {
      announce(t("content.tree.notHere", { title: titleOf(node) }));
      return;
    }
    setProblem(null);
    setRecorded(null);
    const newParent = placement.kind === "on" ? placement.target : (store.find(placement.target)?.parent ?? null);
    let outcome: MoveOutcome;
    try {
      outcome = await flow.run(id, titleOf(node), moveInput(placement, store.find, scope.changeset));
    } catch (error) {
      setProblem(error);
      announce(t("content.tree.moveRefused", { title: titleOf(node) }));
      return;
    }
    if (outcome.kind === "cancelled") {
      focusRow(id);
      return;
    }
    await settled(id, titleOf(node), newParent, outcome, `${titleOf(node)}: ${describe(placement)}`);
  };

  /**
   * After a move: the tree read again and the new parent open; focus on the moved page where it is loaded, else on its
   * parent (or the level's Show more), saying where it went; a move recorded in a new changeset says so instead.
   */
  const settled = async (id: string, title: string, parent: string | null, outcome: Exclude<MoveOutcome, { kind: "cancelled" }>, message: string) => {
    setCut(null);
    if (outcome.kind === "recorded") {
      setRecorded({ title, changeset: outcome.changeset });
      announce(t("content.tree.recorded", { title, changeset: outcome.changeset.title }));
      focusRow(id);
      return;
    }
    await store.refresh();
    if (parent !== null) await expand(parent);
    if (store.node(id)) {
      announce(message);
      focusRow(id);
    } else {
      announce(t("content.tree.movedOutOfView", { title, parent: parent !== null ? titleOf(store.node(parent)) : t("content.tree.topLevel") }));
      focusRow(parent ?? `more:${TOP}`);
    }
  };

  const afterMoveDialog = (moving: Moving, moved: Moved) => {
    setProblem(null);
    setRecorded(null);
    return settled(moving.id, moving.title, moved.parent, moved.outcome, t("content.tree.moved", { title: moving.title }));
  };

  const sibling = (id: string, offset: -1 | 1): Placement | null => {
    const list = store.siblings(id);
    const index = list.findIndex((n) => n.id === id);
    const next = list[index + offset];
    if (index < 0 || !next) return null;
    return { kind: offset < 0 ? "before" : "after", target: next.id };
  };

  const pasteTarget = (onto: string): Placement | null => {
    if (cut === null || cut === onto) return null;
    const moving = store.find(cut);
    if (!moving) return null;
    const under: Placement = { kind: "on", target: onto };
    if (placeable(moving, under)) return under;
    const after: Placement = { kind: "after", target: onto };
    return placeable(moving, after) ? after : null;
  };

  const runMenu = (node: TreeNode, key: Key) => {
    switch (key) {
      case "open":
        open(node);
        break;
      case "preview":
        previewPage(node);
        break;
      case "child":
        setPending({ kind: "child", node });
        break;
      case "moveTo":
        setPending({ kind: "move", node });
        break;
      case "up":
      case "down": {
        const placement = sibling(node.id, key === "up" ? -1 : 1);
        if (placement) void move(node.id, placement);
        break;
      }
      case "cut":
        setCut(node.id);
        announce(t("content.tree.cutDone", { title: titleOf(node) }));
        break;
      case "pasteUnder":
        if (cut) void move(cut, { kind: "on", target: node.id });
        break;
      case "pasteAfter":
        if (cut) void move(cut, { kind: "after", target: node.id });
        break;
      case "addToChangeset":
        void adding.add(node.id).then(async (ok) => {
          if (!ok) return;
          await store.refresh();
          announce(t("shared.added", { title: titleOf(node) }));
        });
        break;
      case "duplicate":
      case "unpublish":
      case "delete":
        setPending({ kind: "action", action: key, node });
        break;
    }
  };

  const onKeyDownCapture = (e: KeyboardEvent<HTMLDivElement>) => {
    const row = (e.target as HTMLElement).closest('[role="row"]');
    const id = row?.getAttribute("data-key");
    const node = id ? store.node(id) : undefined;
    if (!id || !node || row !== e.target) return;
    const mod = e.ctrlKey || e.metaKey;
    const stop = () => {
      e.preventDefault();
      e.stopPropagation();
    };
    if (e.altKey && (e.key === "ArrowUp" || e.key === "ArrowDown") && movable(id)) {
      stop();
      const placement = sibling(id, e.key === "ArrowUp" ? -1 : 1);
      if (placement) void move(id, placement);
      else announce(t(e.key === "ArrowUp" ? "content.tree.first" : "content.tree.last", { title: titleOf(node) }));
    } else if (mod && e.key.toLowerCase() === "x" && movable(id)) {
      stop();
      setCut(id);
      announce(t("content.tree.cutDone", { title: titleOf(node) }));
    } else if (mod && e.key.toLowerCase() === "v" && cut !== null) {
      stop();
      const placement = pasteTarget(id);
      if (placement) void move(cut, placement);
      else announce(t("content.tree.notHere", { title: titleOf(store.node(cut)) }));
    } else if (e.key === "Escape" && cut !== null) {
      stop();
      setCut(null);
      announce(t("content.tree.cutCancelled"));
    } else if ((e.shiftKey && e.key === "F10") || e.key === "ContextMenu") {
      stop();
      setMenuFor(id);
    }
  };

  // Drag-and-drop: the dragged page is remembered so each target can be checked against the tree rules as it is hovered.
  const dragged = useRef<string | null>(null);
  const live = useRef({ store, placeable });
  live.current = { store, placeable };
  const { dragAndDropHooks } = useDragAndDrop<TreeNode>({
    isDisabled: !mayMove,
    getItems: (keys) =>
      [...keys].flatMap((key) => {
        const node = live.current.store.node(String(key));
        return node ? [{ "text/plain": node.title ?? "", "application/vnd.aronia.entry": node.id }] : [];
      }),
    getAllowedDropOperations: () => ["move"],
    onDragStart: (e) => {
      const key = [...e.keys][0];
      dragged.current = key === undefined ? null : String(key);
    },
    onDragEnd: () => {
      dragged.current = null;
    },
    getDropOperation: (target) => {
      const { store: s, placeable: allowed } = live.current;
      const moving = dragged.current ? s.find(dragged.current) : undefined;
      if (target.type !== "item" || !moving) return "cancel";
      return allowed(moving, { kind: target.dropPosition, target: String(target.key) }) ? "move" : "cancel";
    },
    shouldAcceptItemDrop: (target) => {
      const { store: s, placeable: allowed } = live.current;
      const moving = dragged.current ? s.find(dragged.current) : undefined;
      return moving ? allowed(moving, { kind: "on", target: String(target.key) }) : false;
    },
    onMove: (e) => {
      const key = [...e.keys][0];
      if (key !== undefined) void move(String(key), { kind: e.target.dropPosition, target: String(e.target.key) });
    },
  });

  const top = store.level(TOP);
  const renderLevel = (parent: string): ReactNode[] => {
    const level = store.level(parent);
    const rows: ReactNode[] = (level?.items ?? []).map((node) => {
      const rights = rightsOf(node);
      const readOnly = !writes(rights);
      const canMove = mayMove && writesShared(rights);
      return (
      <TreeItem key={node.id} id={node.id} textValue={titleOf(node)} hasChildItems={node.hasChildren} className="tree-item" onAction={() => open(node)}>
        <TreeItemContent>
          {({ hasChildItems, isDropTarget, isDragging }) => (
            <div className={`tree-row${cut === node.id ? " tree-row-cut" : ""}${isDropTarget ? " tree-row-drop" : ""}${isDragging ? " tree-row-dragging" : ""}`} data-entry={node.id}>
              <span className="tree-name">
                {canMove ? (
                  <AriaButton slot="drag" className="tree-drag" aria-label={t("content.tree.drag", { title: titleOf(node) })}>
                    <Icon name="grip" />
                  </AriaButton>
                ) : null}
                {hasChildItems ? (
                  <AriaButton slot="chevron" className="tree-chevron" aria-label={t("content.tree.expand")}>
                    <Icon name="chevronRight" />
                  </AriaButton>
                ) : (
                  <span className="tree-chevron-space" aria-hidden="true" />
                )}
                <span className={`tree-icon${onSite(node) ? "" : " tree-icon-off"}`} aria-hidden="true">
                  <Icon name="content" />
                </span>
                <span className="tree-title">{titleOf(node)}</span>
                {restricted(node.effectiveVisibility) ? <RestrictedMark requirements={node.effectiveVisibility ?? []} model={model} testId="tree-restricted" /> : null}
                <span className="tree-type">{typeLabel(model, node.type)}</span>
                {node.visibilityChanged ? <span className="chip chip-changeset">{t("content.tree.visibilityChangedHere")}</span> : null}
                {node.moved ? <span className="chip chip-changeset">{t("content.tree.movedHere")}</span> : null}
                {sharedOnly(node, scope.changeset) ? <SharedOnlyChip /> : null}
                {cut === node.id ? <span className="chip chip-accent">{t("content.tree.cut")}</span> : null}
                {readOnly ? (
                  <span className="chip chip-readonly" data-testid="tree-readonly">
                    {t("content.tree.readOnly")}
                  </span>
                ) : null}
              </span>
              <span className="tree-locales">
                <LocaleStatuses statuses={node.statuses} fallback={node.status} />
              </span>
              <OnSite node={node} changeset={scope.changeset} />
              <span className="tree-leases">
                <LeaseAvatars leases={node.leases} />
              </span>
              <RowMenu
                node={node}
                title={titleOf(node)}
                isOpen={menuFor === node.id}
                onOpenChange={(isOpen) => setMenuFor(isOpen ? node.id : null)}
                onAction={(key) => runMenu(node, key)}
                canChild={mayCreate && childTypesFor(model, node.type, scope.site).some((ty) => writesShared(rights) || writesShared(rightsFor(access.data, scope.site, ty.key, null)))}
                canMove={canMove}
                rights={rights}
                canAdd={sharedOnly(node, scope.changeset) && mayRun(access.data, "changesets.addEntry")}
                first={sibling(node.id, -1) === null}
                last={sibling(node.id, 1) === null}
                pasteUnder={cut !== null && cut !== node.id && placeable(store.find(cut) ?? { id: cut, type: "", parent: null }, { kind: "on", target: node.id })}
                pasteAfter={cut !== null && cut !== node.id && placeable(store.find(cut) ?? { id: cut, type: "", parent: null }, { kind: "after", target: node.id })}
                canPreview={canPreview && !!node.url}
              />
            </div>
          )}
        </TreeItemContent>
        {/* Children are in the collection whenever the page has any (a placeholder until they are read), so the row says it can expand. */}
        {node.hasChildren ? renderLevel(node.id) : null}
      </TreeItem>
      );
    });
    if (level === undefined || level.loading) {
      rows.push(
        <TreeItem key={`loading:${parent}`} id={`loading:${parent}`} textValue={t("common.loading")} className="tree-item tree-item-status">
          <TreeItemContent>
            <div className="tree-row tree-row-status">
              <span className="spinner" aria-hidden="true" />
              {t("common.loading")}
            </div>
          </TreeItemContent>
        </TreeItem>,
      );
    } else if (level?.error) {
      rows.push(
        <TreeItem key={`error:${parent}`} id={`error:${parent}`} textValue={t("content.tree.retry")} className="tree-item tree-item-status" onAction={() => void store.load(parent)}>
          <TreeItemContent>
            <div className="tree-row tree-row-status tree-row-error">{t("content.tree.retry")}</div>
          </TreeItemContent>
        </TreeItem>,
      );
    } else if (level?.next) {
      rows.push(
        <TreeItem key={`more:${parent}`} id={`more:${parent}`} textValue={t("content.tree.more")} className="tree-item tree-item-status" onAction={() => void store.load(parent, true)}>
          <TreeItemContent>
            <div className="tree-row tree-row-status tree-row-more" data-testid="tree-more">
              <Icon name="chevronDown" />
              {t("content.tree.more")}
            </div>
          </TreeItemContent>
        </TreeItem>,
      );
    }
    return rows;
  };

  const pendingNode = pending?.node;
  const childParent: FixedParent | undefined = pending?.kind === "child" ? { id: pending.node.id, label: titleOf(pending.node) } : undefined;

  return (
    <div className="content-tree">
      {problem ? (
        <div className="content-problem">
          <ProblemNotice error={problem} changeset={scope.changeset} />
        </div>
      ) : null}
      {adding.error ? (
        <div className="content-problem">
          <ProblemNotice error={adding.error.error} />
        </div>
      ) : null}
      {recorded ? (
        <div className="content-problem">
          <Notice tone="info" role="status" testId="move-recorded">
            {t("content.tree.recorded", { title: recorded.title, changeset: recorded.changeset.title })}{" "}
            <Link to="/changesets/$id" params={{ id: recorded.changeset.id }}>
              {t("content.tree.openChangeset")}
            </Link>
          </Notice>
        </div>
      ) : null}
      {top === undefined || (top.loading && top.items.length === 0) ? (
        <Loading label={t("common.loading")} />
      ) : top.error && top.items.length === 0 ? (
        <ProblemNotice error={top.error} />
      ) : top.items.length === 0 ? (
        <div className="card">
          <EmptyState icon="tree" title={t("content.tree.empty")} />
        </div>
      ) : (
        <>
          <div className="tree-card" onKeyDownCapture={onKeyDownCapture}>
            {/* The columns' names, for the eye: each cell says its own in words for assistive technology. */}
            <div className="tree-head" aria-hidden="true">
              <span className="tree-head-name">{t("content.col.page")}</span>
              <span>{t("content.col.locales")}</span>
              <span>{t("content.col.onSite")}</span>
              <span>{t("content.col.leases")}</span>
              <span />
            </div>
            <Tree
              ref={treeRef}
              aria-label={t("content.tree.label")}
              className="tree"
              expandedKeys={expanded}
              onExpandedChange={(keys) => {
                for (const key of keys) if (!expanded.has(key)) void store.load(String(key));
                setExpanded(new Set(keys));
              }}
              dragAndDropHooks={dragAndDropHooks}
              data-testid="content-tree"
            >
              {renderLevel(TOP)}
            </Tree>
          </div>
          <p className="muted content-hint content-keys" id="tree-keys">
            {mayMove ? t("content.tree.keys") : t("content.tree.keysRead")}
          </p>
          {!scope.changeset && mayMove ? <p className="muted content-hint">{t("content.tree.sharedMoves")}</p> : null}
        </>
      )}
      <div role="status" aria-live="polite" className="visually-hidden" data-testid="tree-announcer">
        {announcement}
      </div>
      <MoveDialog
        moving={pending?.kind === "move" ? { id: pending.node.id, type: pending.node.type, title: titleOf(pending.node) } : null}
        model={model}
        scope={scope}
        onClose={() => setPending(null)}
        onMoved={(moving, moved) => void afterMoveDialog(moving, moved)}
      />
      <MoveConfirmDialog flow={flow} />
      <NewEntryDialog
        isOpen={pending?.kind === "child"}
        onClose={() => setPending(null)}
        types={pending?.kind === "child" ? childTypesFor(model, pending.node.type, scope.site).filter((ty) => canPlace(model, ty.key, pending.node.type)) : []}
        scope={{ model, site: scope.site, changeset: scope.changeset, locale: scope.locale }}
        parent={childParent}
        heading={t("content.tree.newChild")}
      />
      <EntryActionDialog
        action={pending?.kind === "action" ? pending.action : null}
        entry={pendingNode?.id ?? ""}
        title={titleOf(pendingNode)}
        changeset={scope.changeset}
        page
        onClose={() => setPending(null)}
        onDone={(action, result) => {
          void store.refresh();
          announce(t("content.action.done", { title: titleOf(pendingNode) }));
          if (action === "duplicate") focusRow(result.entry.id);
          else if (pendingNode) focusRow(pendingNode.id);
        }}
      />
    </div>
  );
}

function RowMenu({
  node,
  title,
  isOpen,
  onOpenChange,
  onAction,
  canChild,
  canMove,
  rights,
  canAdd,
  first,
  last,
  pasteUnder,
  pasteAfter,
  canPreview = false,
}: {
  node: TreeNode;
  title: string;
  isOpen: boolean;
  onOpenChange: (open: boolean) => void;
  onAction: (key: Key) => void;
  canChild: boolean;
  canMove: boolean;
  /** What the actor may do with the page where the view has it. */
  rights: Rights;
  canAdd: boolean;
  first: boolean;
  last: boolean;
  pasteUnder: boolean;
  pasteAfter: boolean;
  /** The page has an address in this view's layer, and the admin can preview it (full screen, M22-A). */
  canPreview?: boolean;
}) {
  const { t } = useI18n();
  const access = useAccess();
  const live = node.statuses.some((s) => s.status !== "unpublished") || node.status !== "unpublished";
  const disabled: string[] = [];
  if (first) disabled.push("up");
  if (last) disabled.push("down");
  return (
    <MenuTrigger isOpen={isOpen} onOpenChange={onOpenChange}>
      <AriaButton className="icon-button tree-menu-button" aria-label={t("content.tree.actions", { title })}>
        <Icon name="more" />
      </AriaButton>
      <Popover className="popover menu-popover" placement="bottom end" offset={4}>
        <Menu className="menu" aria-label={t("content.tree.actions", { title })} onAction={onAction} disabledKeys={disabled}>
          <MenuItem id="open" className="menu-item" textValue={t("content.tree.open")}>
            <Icon name="pencil" />
            {t("content.tree.open")}
          </MenuItem>
          {canPreview ? (
            <MenuItem id="preview" className="menu-item" textValue={t("content.tree.preview")}>
              <Icon name="fullScreen" />
              {t("content.tree.preview")}
            </MenuItem>
          ) : null}
          {canAdd ? (
            <MenuItem id="addToChangeset" className="menu-item" textValue={t("shared.add")}>
              <Icon name="plus" />
              {t("shared.add")}
            </MenuItem>
          ) : null}
          {canChild ? (
            <MenuItem id="child" className="menu-item" textValue={t("content.tree.newChild")}>
              <Icon name="plus" />
              {t("content.tree.newChild")}
            </MenuItem>
          ) : null}
          {canMove ? (
            <>
              <Separator className="menu-separator" />
              <MenuItem id="moveTo" className="menu-item" textValue={t("content.tree.moveTo")}>
                <Icon name="move" />
                {t("content.tree.moveTo")}
              </MenuItem>
              <MenuItem id="up" className="menu-item" textValue={t("content.tree.up")}>
                <Icon name="arrowUp" />
                {t("content.tree.up")}
              </MenuItem>
              <MenuItem id="down" className="menu-item" textValue={t("content.tree.down")}>
                <Icon name="arrowDown" />
                {t("content.tree.down")}
              </MenuItem>
              <MenuItem id="cut" className="menu-item" textValue={t("content.tree.cutAction")}>
                <Icon name="cut" />
                {t("content.tree.cutAction")}
              </MenuItem>
              {pasteUnder ? (
                <MenuItem id="pasteUnder" className="menu-item" textValue={t("content.tree.pasteUnder")}>
                  <Icon name="arrowDown" />
                  {t("content.tree.pasteUnder")}
                </MenuItem>
              ) : null}
              {pasteAfter ? (
                <MenuItem id="pasteAfter" className="menu-item" textValue={t("content.tree.pasteAfter")}>
                  <Icon name="arrowDown" />
                  {t("content.tree.pasteAfter")}
                </MenuItem>
              ) : null}
            </>
          ) : null}
          <Separator className="menu-separator" />
          {mayRun(access.data, "entries.duplicate") ? (
            <MenuItem id="duplicate" className="menu-item" textValue={t("content.action.duplicate")}>
              <Icon name="copy" />
              {t("content.action.duplicate")}
            </MenuItem>
          ) : null}
          {live && mayRun(access.data, "entries.unpublish") && rights.variant.includes("content.publish") ? (
            <MenuItem id="unpublish" className="menu-item" textValue={t("content.action.unpublish")}>
              <Icon name="close" />
              {t("content.action.unpublish")}
            </MenuItem>
          ) : null}
          {mayRun(access.data, "entries.delete") && rights.invariant.includes("content.delete") ? (
            <MenuItem id="delete" className="menu-item menu-item-danger" textValue={t("content.action.delete")}>
              <Icon name="trash" />
              {t("content.action.delete")}
            </MenuItem>
          ) : null}
        </Menu>
      </Popover>
    </MenuTrigger>
  );
}

/** Deleted pages (entries.find with deleted, the tree's types), each with Restore. */
function DeletedPages({ model, site, changeset }: { model: FormModel; site: string; changeset: string | null }) {
  const { t } = useI18n();
  const { api } = useApp();
  const access = useAccess();
  const types = [...model.types.values()].filter((ty) => ty.tree).map((ty) => ty.key);
  const [restoring, setRestoring] = useState<{ id: string; title: string } | null>(null);
  const query = useInfiniteQuery({
    queryKey: ["content", "deleted", site, changeset, types],
    queryFn: ({ pageParam }) => api.call("entries.find", { type: types, site, deleted: true, sort: "-updatedAt", limit: 50, ...(changeset ? { changeset } : {}), ...(pageParam ? { cursor: pageParam } : {}) }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.next ?? null,
  });
  const items = useMemo(() => query.data?.pages.flatMap((p) => p.items) ?? [], [query.data]);
  if (query.isPending) return <Loading label={t("common.loading")} />;
  if (query.isError) return <ProblemNotice error={query.error} />;
  return (
    <>
      {items.length === 0 ? (
        <div className="card">
          <EmptyState icon="trash" title={t("content.deleted.empty")} />
        </div>
      ) : (
        <div className="table-card">
          <table className="list" data-testid="deleted-pages">
            <caption className="visually-hidden">{t("content.deleted.caption")}</caption>
            <thead>
              <tr>
                <th scope="col">{t("content.col.title")}</th>
                <th scope="col">{t("content.col.type")}</th>
                <th scope="col">{t("content.col.edited")}</th>
                <th scope="col">
                  <span className="visually-hidden">{t("content.col.actions")}</span>
                </th>
              </tr>
            </thead>
            <tbody>
              {items.map((item) => (
                <tr key={item.id}>
                  <td data-label={t("content.col.title")}>
                    <span className="cell-title">{item.title ?? t("entry.untitled")}</span>
                    {item.unplacedChildren ? (
                      <span className="cell-detail" data-testid="deleted-children">
                        {t("content.deleted.children", { count: item.unplacedChildren })}
                      </span>
                    ) : null}
                  </td>
                  <td data-label={t("content.col.type")} className="cell-muted">
                    {typeLabel(model, item.type)}
                  </td>
                  <td data-label={t("content.col.edited")} className="cell-muted cell-nowrap">
                    <RelativeTime value={item.lastEdit?.at ?? item.updatedAt} />
                  </td>
                  <td className="cell-actions">
                    {mayRun(access.data, "entries.restore") ? (
                      <Button size="sm" icon="restore" onPress={() => setRestoring({ id: item.id, title: item.title ?? t("entry.untitled") })}>
                        {t("content.action.restore")}
                      </Button>
                    ) : null}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      {query.hasNextPage ? (
        <div className="load-more">
          <Button onPress={() => void query.fetchNextPage()} isDisabled={query.isFetchingNextPage}>
            {query.isFetchingNextPage ? t("common.loading") : t("content.more")}
          </Button>
        </div>
      ) : null}
      <EntryActionDialog
        action={restoring ? "restore" : null}
        entry={restoring?.id ?? ""}
        title={restoring?.title ?? ""}
        changeset={changeset}
        page
        onClose={() => setRestoring(null)}
        onDone={() => void query.refetch()}
      />
      {changeset ? <Notice tone="info">{t("content.deleted.changeset")}</Notice> : null}
    </>
  );
}

/** Whether any of the page's variants is published (the page is on the site, as published). */
function onSite(node: TreeNode): boolean {
  return node.statuses.some((s) => s.status !== "unpublished") || (node.statuses.length === 0 && node.status !== "unpublished");
}

/**
 * The page on the site: a check when it is published (and a token when the layer has changes to it not published yet:
 * the changeset's colour in a changeset, neutral in the shared draft), else "Not on the site".
 */
function OnSite({ node, changeset }: { node: TreeNode; changeset: string | null }) {
  const { t } = useI18n();
  const changed = node.statuses.some((s) => s.status === "changed") || node.status === "changed";
  if (!onSite(node)) {
    return (
      <span className="tree-site tree-site-off">
        <span className="tree-site-dot" aria-hidden="true" />
        {t("content.tree.notOnSite")}
      </span>
    );
  }
  return (
    <span className="tree-site">
      <Icon name="check" className="tree-site-check" />
      <span className="visually-hidden">{t("content.tree.onSite")}</span>
      {changed ? <span className={`badge ${changeset ? "badge-tone-changeset" : "badge-tone-neutral"} tree-site-changed`}>{t("status.changed")}</span> : null}
    </span>
  );
}
