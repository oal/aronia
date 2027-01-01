// The site's page tree (docs/spec/13-admin.md#content), one component over one store (treeStore.ts): in the panel's Site
// tab (`panel`), compact rows to pick from, and on the stage (`stage`, /admin/content), the same rows with columns to
// organise by. It is React Aria's Tree over sites.tree in the tab's layer, a level at a time (arrows, Home and End,
// type-ahead; Enter opens the page in the editor). Pages move by drag and drop or from the keyboard (Alt+Up and Alt+Down
// among siblings, Ctrl+X and Ctrl+V to cut and paste, Move to… in each row's menu, which Shift+F10 opens), always as one
// entries.move in the tab's layer; drops the manifest's tree rules don't allow aren't offered, and the core's refusals
// show. A published page's move in the shared draft shows the addresses it changes first (moveFlow). The panel's tree
// marks the page on the stage, opens the pages above it and brings it into view, and shows the first pages of a long
// level, with a row that opens the whole of it on the stage.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useNavigate, useRouterState } from "@tanstack/react-router";
import { useCallback, useEffect, useLayoutEffect, useRef, useState, useSyncExternalStore, type Dispatch, type KeyboardEvent, type ReactNode, type SetStateAction } from "react";
import { Button as AriaButton, Menu, MenuItem, MenuTrigger, Popover, Separator, Tooltip, TooltipTrigger, Tree, TreeItem, TreeItemContent, useDragAndDrop, type Key } from "react-aria-components";
import { mayRun, useAccess, useAccessIn, useApp, usePreviewTemplate } from "../../app.js";
import { Icon, type IconName } from "../../components/icons.js";
import { sharedOnly, useAddToChangeset } from "../../components/sharedDraft.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Button, EmptyState, Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import type { PlainKey } from "../../i18n/types.js";
import { useStaged, useStagedTitle } from "../../components/frame.js";
import { typeLabel, type FormModel } from "../../model/form.js";
import type { FixedParent } from "../../editor/CreateEntry.js";
import { EntryActionDialog, type EntryAction } from "./EntryActions.js";
import { MoveDialog, type Moved, type Moving } from "./MoveDialog.js";
import { MoveConfirmDialog, useMoveConfirmation, type MoveOutcome } from "./moveFlow.js";
import { NewEntryDialog } from "./NewEntry.js";
import { describeProblem } from "../../api.js";
import { PresenceAvatars } from "../../components/PresenceAvatars.js";
import { LocaleStatuses } from "./parts.js";
import { useMounts } from "./mounts.js";
import { childTypesFor, mayPlace, moveInput, type Placed, type Placement } from "./rules.js";
import { TOP, treeStoreFor, type TreeNode, type TreeScope } from "./treeStore.js";
import { RestrictedMark } from "../../editor/VisibilityPanel.js";
import { restricted } from "../../model/visibility.js";
import { sitePath } from "../../editor/preview/link.js";
import { mayCreateUnder, mayDuplicate, rightsFor, writes, writesShared, type Rights } from "../../model/rights.js";

/** The most pages of a level the panel shows from its start; the rest are on the stage. */
export const PANEL_LEVEL = 40;

/** How long the panel's tree stands before it is read again when the window or the tab comes back. */
const PANEL_STALE_MS = 30_000;

/** How long a row that should have the focus is waited for once what brings it is read. */
const FOCUS_WAIT_MS = 1_000;

/** The pages open in the tree, kept by whoever outlives it (a change of layer draws a new tree). */
export interface Expansion {
  keys: ReadonlySet<Key> | null;
  set: Dispatch<SetStateAction<ReadonlySet<Key> | null>>;
}

/** What the panel remembers of its tree while another layer's is drawn. */
export interface TreeMemory {
  /** The pages the person folded: nothing but the person, or a page opened under them, opens them again. */
  readonly folded: Set<string>;
  /** The page on the stage as it was last brought into view. */
  revealed: string | null;
  /** The rows that were in view as the last tree went, with how far down each was. */
  inView: readonly (readonly [string, number])[] | null;
}

/** What is said at the tree's lower edge, and the page it is about. */
type Said = { id: string; error: unknown } | { id: string; title: string; changeset: { id: string; title: string } };

/** What the row's menu or a shortcut asked for. */
type Pending = { kind: "action"; action: EntryAction; node: TreeNode } | { kind: "move"; node: TreeNode } | { kind: "child"; node: TreeNode };

export interface PageTreeProps {
  model: FormModel;
  scope: TreeScope;
  variant: "panel" | "stage";
  expansion: Expansion;
  /** The page whose level is shown (a long section on the stage); the whole site without one. */
  root?: string | null;
  /** What is remembered from tree to tree (the panel's). */
  memory?: TreeMemory;
  /** The entry on the stage. */
  openId?: string | null;
  /** Whether it is known to be a page of the tree: the tree isn't asked for its place before that, since an article has none. */
  openRead?: boolean;
  /** The locale the page on the stage is in: a page picked opens in it where it has it. */
  keepLocale?: string | null;
  /** Whether the tree can be seen: hidden, it reads nothing and says nothing. */
  shown?: boolean;
  /** A page or a list was picked. */
  onPick?: (() => void) | undefined;
}

/** Draws a tree per site, layer and locale: nothing cut or asked in one is carried into another. */
export function PageTree(props: PageTreeProps) {
  const { site, changeset, locale } = props.scope;
  return <TreeOf key={`${site}|${changeset ?? ""}|${locale ?? ""}|${props.root ?? ""}`} {...props} />;
}

function TreeOf({ model, scope, variant, expansion, root = null, memory: given, openId = null, openRead = true, keepLocale = null, shown = true, onPick }: PageTreeProps) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const client = useQueryClient();
  const navigate = useNavigate();
  const access = useAccessIn(scope.changeset);
  const panel = variant === "panel";
  const testId = panel ? "panel-tree" : "content-tree";
  const from = root ?? TOP;
  const [store] = useState(() => treeStoreFor(api, scope));
  useSyncExternalStore(store.subscribe, store.getVersion, store.getVersion);
  const expanded: ReadonlySet<Key> = expansion.keys ?? NONE;
  const { set: setKeys } = expansion;
  const [own] = useState<TreeMemory>(() => ({ folded: new Set(), revealed: null, inView: null }));
  const memory = given ?? own;
  const setExpanded = useCallback((next: (keys: ReadonlySet<Key>) => ReadonlySet<Key>) => setKeys((keys) => next(keys ?? NONE)), [setKeys]);
  const latestKeys = useRef(expansion.keys);
  latestKeys.current = expansion.keys;
  // Read again with everything else under ["content"] (refresh.ts), and only while it can be seen.
  useQuery({
    queryKey: ["content", "tree", scope.site, scope.changeset, scope.locale, variant, from],
    enabled: shown,
    staleTime: panel ? PANEL_STALE_MS : 0,
    queryFn: async () => {
      if (store.level(from)) await store.refresh();
      const open = [...(latestKeys.current ?? NONE)].map(String);
      await Promise.all([from, ...open].map((id) => store.load(id)));
      if (latestKeys.current === null) {
        // The first time a site shows, its one top page (the front page) is open.
        const items = store.level(from)?.items ?? [];
        const first = items.length === 1 && items[0]?.hasChildren ? items[0].id : null;
        setKeys((keys) => keys ?? new Set(first ? [first] : []));
        if (first) await store.load(first);
      }
      return store.getVersion();
    },
  });
  const [cut, setCut] = useState<string | null>(null);
  const [menuFor, setMenuFor] = useState<string | null>(null);
  const [pending, setPending] = useState<Pending | null>(null);
  const [notice, setNotice] = useState<Said | null>(null);
  const [announcement, setAnnouncement] = useState("");
  const flow = useMoveConfirmation();
  const adding = useAddToChangeset(scope.changeset);
  const treeRef = useRef<HTMLDivElement>(null);
  /** The row to focus once it shows; `id` is null until it is known which. */
  const focusAfter = useRef<{ id: string | null } | null>(null);
  const mayMove = mayRun(access.data, "entries.move");
  const mayCreate = mayRun(access.data, "entries.create");
  const mounted = useMounts(model, scope, shown);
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

  const giveFocus = useCallback(() => {
    const id = focusAfter.current?.id ?? null;
    const row = id === null ? null : rowOf(treeRef.current, id);
    if (!row) return;
    focusAfter.current = null;
    row.focus();
  }, []);
  /**
   * After a change, focus goes to the page it was about (where it moved to), or to what `pick` answers once `read` is
   * done. It is given up when the row still doesn't show then, and when the person does something else.
   */
  const focusRow = (pick: string | (() => string | null), read: Promise<unknown> = Promise.resolve()) => {
    const request: { id: string | null } = { id: typeof pick === "string" ? pick : null };
    focusAfter.current = request;
    const then = () => {
      if (focusAfter.current !== request) return;
      if (typeof pick === "function") request.id = pick();
      giveFocus();
      setTimeout(() => {
        if (focusAfter.current === request) focusAfter.current = null;
      }, FOCUS_WAIT_MS);
    };
    void read.then(then, then);
  };
  useEffect(giveFocus);
  useEffect(() => {
    const giveUp = () => {
      focusAfter.current = null;
    };
    document.addEventListener("pointerdown", giveUp, true);
    document.addEventListener("keydown", giveUp, true);
    return () => {
      document.removeEventListener("pointerdown", giveUp, true);
      document.removeEventListener("keydown", giveUp, true);
    };
  }, []);

  const clearNotice = () => {
    setNotice(null);
    adding.clear();
  };
  /** A problem in words: what didn't happen, why, and what to do. */
  const announceProblem = (what: string, error: unknown) => {
    const view = describeProblem(error, i18n);
    announce([what, view.message, view.hint].filter((part) => part).map((part) => String(part).replace(/[.\s]+$/, "")).join(". ") + ".");
  };

  const open = (node: TreeNode) => {
    // The locale the page on the stage is in, where this one has it.
    const locale = keepLocale !== null && (node.locales ?? []).includes(keepLocale) ? keepLocale : node.locale;
    void navigate({ to: "/entries/$id", params: { id: node.id }, search: { ...(locale ? { locale } : {}), ...(scope.changeset ? { changeset: scope.changeset } : {}) } });
    onPick?.();
  };
  // Preview: the page on the stage, to look at and go around from, in this view's layer and locale.
  const template = usePreviewTemplate(scope.site, scope.locale);
  const canPreview = template !== null && mayRun(access.data, "preview.createToken");
  const previewPage = (node: TreeNode) => {
    if (!node.url) return;
    onPick?.();
    const locale = node.locale ?? scope.locale;
    void navigate({ to: "/entries/$id", params: { id: node.id }, search: { ...(locale ? { locale } : {}), ...(scope.changeset ? { changeset: scope.changeset } : {}), mode: "browse" } });
  };

  const expand = async (id: string) => {
    memory.folded.delete(id);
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
    clearNotice();
    const newParent = placement.kind === "on" ? placement.target : (store.find(placement.target)?.parent ?? null);
    let outcome: MoveOutcome;
    try {
      outcome = await flow.run(id, titleOf(node), moveInput(placement, store.find, scope.changeset));
    } catch (error) {
      setNotice({ id, error });
      announceProblem(t("content.tree.moveRefused", { title: titleOf(node) }), error);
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
      setNotice({ id, title, changeset: outcome.changeset });
      announce(t("content.tree.recorded", { title, changeset: outcome.changeset.title }));
      focusRow(id);
      return;
    }
    await store.refresh();
    if (parent !== null) await expand(parent);
    if (store.node(id)) {
      void store.keep(id);
      announce(message);
      focusRow(id);
    } else {
      announce(t("content.tree.movedOutOfView", { title, parent: parent !== null ? titleOf(store.node(parent)) : t("content.tree.topLevel") }));
      focusRow(parent ?? `more:${TOP}`);
    }
  };

  const afterMoveDialog = (moving: Moving, moved: Moved) => {
    clearNotice();
    return settled(moving.id, moving.title, moved.parent, moved.outcome, t("content.tree.moved", { title: moving.title }));
  };

  const sibling = (id: string, offset: -1 | 1): Placement | null => {
    const list = store.siblings(id);
    const index = list.findIndex((n) => n.id === id);
    const next = list[index + offset];
    if (index < 0 || !next) return null;
    return { kind: offset < 0 ? "before" : "after", target: next.id };
  };

  /** Moves a page one place among its siblings; at the end of what is read of them, more is read first. */
  const step = async (node: TreeNode, offset: -1 | 1) => {
    const parent = store.find(node.id)?.parent ?? TOP;
    if (!store.siblings(node.id).some((n) => n.id === node.id)) {
      // Pinned from further down than what is read: the place is chosen in the dialog.
      setPending({ kind: "move", node });
      return;
    }
    if (offset === 1 && sibling(node.id, 1) === null && store.level(parent)?.next) await store.load(parent, true);
    const placement = sibling(node.id, offset);
    if (placement) await move(node.id, placement);
    else announce(t(offset < 0 ? "content.tree.first" : "content.tree.last", { title: titleOf(node) }));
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
      case "down":
        void step(node, key === "up" ? -1 : 1);
        break;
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
        clearNotice();
        void adding.add(node.id).then((ok) => (ok ? announce(t("shared.added", { title: titleOf(node) })) : undefined));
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
      void step(node, e.key === "ArrowUp" ? -1 : 1);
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

  // Drag and drop: the dragged page is remembered so each target can be checked against the tree rules as it is hovered.
  const dragged = useRef<string | null>(null);
  const [dragging, setDragging] = useState(false);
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
      // After the browser has taken the drag: a change to the page while it starts can end it.
      setTimeout(() => setDragging(dragged.current !== null));
    },
    onDragEnd: () => {
      dragged.current = null;
      setDragging(false);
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


  // The page on the stage: the pages above it open, and it is brought into view, once for each page that shows there.
  const revealed = useRef<string | null>(null);
  const [toShow, setToShow] = useState<string | null>(null);
  useEffect(() => {
    if (!panel || !shown || revealed.current === openId) return;
    if (openId !== null && !openRead && !store.node(openId)) return;
    revealed.current = openId;
    if (openId === null) {
      store.release("stage");
      return;
    }
    // In another layer the same page keeps the scroll, and what the person folded.
    const fresh = memory.revealed !== openId;
    memory.revealed = openId;
    void store.reveal("stage", openId).then((above) => {
      if (above === null) return;
      if (fresh) for (const id of above) memory.folded.delete(id);
      const closed = above.filter((id) => !memory.folded.has(id));
      if (closed.length > 0) setExpanded((keys) => (closed.every((id) => keys.has(id)) ? keys : new Set([...keys, ...closed])));
      if (fresh) setToShow(openId);
    });
  }, [panel, shown, openId, openRead, store, setExpanded, memory]);
  // Moved by someone else under a folded page, it shows again; under one the person folded, that page's row says so.
  const above = panel && openId !== null ? store.above(openId) : [];
  const toOpen = above.filter((id) => !expanded.has(id) && !memory.folded.has(id)).join(" ");
  useEffect(() => {
    if (toOpen === "" || !shown || expansion.keys === null) return;
    const ids = toOpen.split(" ");
    setExpanded((keys) => new Set([...keys, ...ids]));
    for (const id of ids) void store.load(id);
  }, [toOpen, shown, expansion.keys, setExpanded, store]);
  const inside = above.findLast((id) => !expanded.has(id)) ?? null;
  // Another layer's tree begins where this one was scrolled to, at the first row in view that it has too.
  useLayoutEffect(() => {
    if (!panel) return;
    const tree = treeRef;
    return () => {
      memory.inView = rowsInView(tree.current);
    };
  }, [panel, memory]);
  const placing = useRef(true);
  const place = () => {
    const seen = placing.current ? memory.inView?.find(([id]) => rowOf(treeRef.current, id)) : undefined;
    if (seen) keepAt(rowOf(treeRef.current, seen[0])!, seen[1]);
  };
  const latestPlace = useRef(place);
  latestPlace.current = place;
  useLayoutEffect(() => {
    if (panel && shown) latestPlace.current();
  });
  const first = store.level(from);
  const settledRows = first !== undefined && !first.loading && [...expanded].every((id) => !store.level(String(id))?.loading);
  useEffect(() => {
    if (!panel || !shown || !settledRows || !placing.current) return;
    // The tree grid draws the rows it was given a few frames after they are read.
    let left = 10;
    let frame = requestAnimationFrame(function next() {
      latestPlace.current();
      if (--left > 0 && placing.current) frame = requestAnimationFrame(next);
      else {
        placing.current = false;
        memory.inView = null;
      }
    });
    return () => cancelAnimationFrame(frame);
  }, [panel, shown, settledRows, memory]);
  useEffect(() => {
    const stop = () => {
      placing.current = false;
    };
    const events = ["wheel", "pointerdown", "keydown"] as const;
    for (const name of events) document.addEventListener(name, stop, { capture: true, passive: true });
    return () => {
      for (const name of events) document.removeEventListener(name, stop, { capture: true });
    };
  }, []);
  useLayoutEffect(() => {
    if (toShow === null || !shown) return;
    const row = rowOf(treeRef.current, toShow);
    if (!row) return;
    setToShow(null);
    // Never under what the person is doing in the tree: a row they are on, a page they drag, a menu they opened.
    const at = document.activeElement?.closest('[role="row"]');
    if (dragging || menuFor !== null || (at && at !== row && treeRef.current?.contains(at))) return;
    if (!inView(row)) row.scrollIntoView?.({ block: "center" });
  });
  // React Aria passes no aria-current on, so it is set on the row itself.
  useLayoutEffect(() => {
    for (const row of treeRef.current?.querySelectorAll('[role="row"][aria-current]') ?? []) if (row.getAttribute("data-key") !== openId) row.removeAttribute("aria-current");
    if (openId !== null) rowOf(treeRef.current, openId)?.setAttribute("aria-current", "page");
  });

  /** The page on the stage was deleted: the page above it shows instead, else the tree to organise. */
  const leave = (node: TreeNode) => {
    const parent = store.find(node.id)?.parent ?? null;
    const above = parent === null ? undefined : store.node(parent);
    if (above) open(above);
    else void navigate({ to: "/content", search: {} });
  };

  const tip = useWholeTitle();
  const top = store.level(from);
  /** What shows of a level, and the row that leads to the rest of it (null: all of it shows). */
  const cutOff = (parent: string): { items: readonly TreeNode[]; all: string | null; unread: boolean } => {
    const level = store.level(parent);
    const items = level?.items ?? [];
    if (!panel) return { items, all: null, unread: false };
    const pinned = store.pinnedIn(parent);
    const whole = level !== undefined && level.next === null;
    if (items.length <= PANEL_LEVEL && whole) return { items: [...items, ...pinned], all: null, unread: false };
    const stays = (n: TreeNode) => n.id === openId || n.id === inside || n.id === cut || store.keeps(n.id) || expanded.has(n.id) || marksOf(n, scope.changeset).some((m) => m.edit);
    const count = whole ? { count: items.length, more: false } : (level?.count ?? null);
    const name = parent === TOP ? null : titleOf(store.node(parent));
    return {
      items: [...items.slice(0, PANEL_LEVEL), ...items.slice(PANEL_LEVEL).filter(stays), ...pinned],
      all: count !== null ? t(count.more ? "content.tree.allOver" : "content.tree.allCount", { count: i18n.number(count.count) }) : name === null ? t("content.tree.allPages") : t("content.tree.allUnder", { title: name }),
      // Edits are known among the pages read, not among the rest.
      unread: !whole,
    };
  };
  /** What the person can make under a page: the types listed there (articles) first. */
  const underPage = (node: TreeNode) => [...mounted(node.id), ...childTypesFor(model, node.type, scope.site)].filter((ty) => mayCreateUnder(access.data, scope.site, ty, [node.id, ...store.above(node.id)]));
  const renderLevel = (parent: string): ReactNode[] => {
    const level = store.level(parent);
    const { items, all, unread } = cutOff(parent);
    const rows: ReactNode[] = items.map((node) => {
      const rights = rightsOf(node);
      const readOnly = !writes(rights);
      const canMove = mayMove && writesShared(rights);
      const canChild = mayCreate && underPage(node).length > 0;
      const title = titleOf(node);
      const marks = marksOf(node, scope.changeset);
      const isOpen = node.id === openId;
      const off = !onSite(node);
      const front = parent === TOP && items.length === 1;
      const icon: IconName = front ? "home" : node.hasChildren ? "folder" : "content";
      // The name says what the marks say, after the title: type-ahead goes by the title alone.
      const name = [title, ...marks.map((m) => t(m.words)), ...(node.id === inside ? [t("content.tree.openInside")] : []), ...(readOnly ? [t("content.tree.readOnly")] : []), ...(cut === node.id ? [t("content.tree.cut")] : [])].join(", ");
      return (
        <TreeItem
          key={node.id}
          id={node.id}
          textValue={title}
          aria-label={name}
          hasChildItems={node.hasChildren}
          className={`tree-item${isOpen ? " tree-item-open" : ""}${node.id === inside ? " tree-item-inside" : ""}`}
          onAction={() => open(node)}
          onPointerEnter={(e) => (e.pointerType === "touch" ? undefined : tip.show(e.currentTarget as HTMLElement))}
          onPointerLeave={tip.hide}
        >
          <TreeItemContent>
            {({ hasChildItems, isDropTarget, isDragging, level: depth }) => (
              <div className={`tree-row${cut === node.id ? " tree-row-cut" : ""}${isDropTarget ? " tree-row-drop" : ""}${isDragging ? " tree-row-dragging" : ""}`} data-entry={node.id}>
                <Guides depth={depth} />
                {hasChildItems ? (
                  <AriaButton slot="chevron" className="tree-chevron" aria-label={t("content.tree.expand")}>
                    <Icon name="chevronRight" />
                  </AriaButton>
                ) : (
                  <span className="tree-chevron-space" aria-hidden="true" />
                )}
                <span className={`tree-name${node.hasChildren ? " tree-name-holds" : ""}${off ? " tree-name-off" : ""}`}>
                  <span className="tree-icon">
                    <Icon name={icon} />
                    {canMove ? (
                      <AriaButton slot="drag" className="tree-drag" aria-label={t("content.tree.drag", { title })}>
                        <Icon name="grip" />
                      </AriaButton>
                    ) : null}
                  </span>
                  <span className="tree-title">{isOpen ? <OpenTitle id={node.id} saved={title} locale={scope.locale} /> : title}</span>
                  {panel ? null : <span className="tree-type">{typeLabel(model, node.type)}</span>}
                </span>
                <span className="tree-marks">
                  {restricted(node.effectiveVisibility) ? <RestrictedMark requirements={node.effectiveVisibility ?? []} model={model} testId="tree-restricted" /> : null}
                  {readOnly ? <Mark icon="readOnly" words={t("content.tree.readOnly")} testId="tree-readonly" /> : null}
                  {marks.map((m) => (
                    <Mark key={m.words} icon={m.icon} words={t(m.words)} tone={m.tone} testId={m.testId} />
                  ))}
                  {panel ? <PresenceAvatars entry={node.id} leases={node.leases} /> : null}
                </span>
                {panel ? null : (
                  <>
                    <span className="tree-locales">
                      <LocaleStatuses statuses={node.statuses} fallback={node.status} />
                    </span>
                    <OnSite node={node} changeset={scope.changeset} />
                    <span className="tree-leases">
                      <PresenceAvatars entry={node.id} leases={node.leases} />
                    </span>
                  </>
                )}
                <span className="tree-acts">
                  {canChild ? (
                    <AriaButton className="tree-act tree-add" aria-label={t("content.tree.newUnder", { title })} onPress={() => setPending({ kind: "child", node })}>
                      <Icon name="plus" />
                    </AriaButton>
                  ) : null}
                  <RowMenu
                    node={node}
                    title={title}
                    isOpen={menuFor === node.id}
                    onOpenChange={(isMenuOpen) => {
                      tip.hide();
                      setMenuFor(isMenuOpen ? node.id : null);
                    }}
                    onAction={(key) => runMenu(node, key)}
                    canChild={canChild}
                    canMove={canMove}
                    rights={rights}
                    canAdd={sharedOnly(node, scope.changeset) && mayRun(access.data, "changesets.addEntry")}
                    first={sibling(node.id, -1) === null && store.siblings(node.id).some((n) => n.id === node.id)}
                    last={sibling(node.id, 1) === null && !level?.next}
                    pasteUnder={cut !== null && cut !== node.id && placeable(store.find(cut) ?? { id: cut, type: "", parent: null }, { kind: "on", target: node.id })}
                    pasteAfter={cut !== null && cut !== node.id && placeable(store.find(cut) ?? { id: cut, type: "", parent: null }, { kind: "after", target: node.id })}
                    canPreview={canPreview && !!node.url}
                  />
                </span>
              </div>
            )}
          </TreeItemContent>
          {/* Children are in the collection whenever the page has any (a placeholder until they are read), so the row says it can expand. */}
          {node.hasChildren ? renderLevel(node.id) : null}
        </TreeItem>
      );
    });
    const status = (key: string, words: string, className: string, drawn: ReactNode, onAction?: () => void, note?: string) => (
      <TreeItem key={`${key}:${parent}`} id={`${key}:${parent}`} textValue={words} aria-label={note ? `${words}, ${note}` : words} className="tree-item tree-item-status" {...(onAction ? { onAction } : {})}>
        <TreeItemContent>
          {({ level: depth }) => (
            <div className={`tree-row tree-row-status ${className}`} data-testid={`tree-${key}`}>
              <Guides depth={depth} />
              <span className="tree-chevron-space" aria-hidden="true" />
              {drawn}
              <span className="tree-status-text">
                {words}
                {note ? <span className="tree-status-note">{note}</span> : null}
              </span>
            </div>
          )}
        </TreeItemContent>
      </TreeItem>
    );
    if (level === undefined || (level.loading && !all)) rows.push(status("loading", t("common.loading"), "", <span className="spinner" aria-hidden="true" />));
    else if (level.error) rows.push(status("error", t("content.tree.retry"), "tree-row-error", <Icon name="alert" />, () => void store.load(parent)));
    else if (all)
      rows.push(
        status("all", all, "tree-row-more", <Icon name="list" />, () => {
          void navigate({ to: "/content", search: parent === TOP ? {} : { under: parent } });
          onPick?.();
        }, unread ? t("content.tree.furtherEdits") : undefined),
      );
    else if (level.next) rows.push(status("more", t("content.tree.more"), "tree-row-more", <Icon name="chevronDown" />, () => void store.load(parent, true)));
    return rows;
  };

  const pendingNode = pending?.node;
  const childParent: FixedParent | undefined = pending?.kind === "child" ? { id: pending.node.id, label: titleOf(pending.node) } : undefined;

  const helping = cut !== null || dragging;
  const saying: Said | null = notice ?? (adding.error ? { id: adding.error.entry, error: adding.error.error } : null);
  // A failed Add to changeset is known here once it has rendered.
  const failed = useRef<unknown>(null);
  useEffect(() => {
    if (failed.current === adding.error) return;
    failed.current = adding.error;
    if (adding.error) announceProblem(t("content.tree.addRefused", { title: titleOf(store.node(adding.error.entry)) }), adding.error.error);
  });
  // Rows brought into view stand clear of what is stuck to the lower edge.
  const footRef = useRef<HTMLDivElement>(null);
  useLayoutEffect(() => {
    const foot = footRef.current;
    // It sticks above the padding of what scrolls, which a scroll margin is measured without.
    const scroller = foot && scrollerOf(foot);
    const under = scroller ? parseFloat(getComputedStyle(scroller).paddingBottom) || 0 : 0;
    treeRef.current?.style.setProperty("--tree-foot", `${foot ? foot.offsetHeight + under : 0}px`);
  });
  // A notice that comes over the row with the focus: the row moves out from under it, once.
  const says = saying !== null;
  useLayoutEffect(() => {
    const row = says ? document.activeElement?.closest<HTMLElement>('[role="row"]') : null;
    if (row && treeRef.current?.contains(row)) clearOfFoot(row);
  }, [says]);

  return (
    <div className={`content-tree content-tree-${variant}`} onFocus={(e) => (rowFocused(e.target) ? clearOfFoot(e.target) : undefined)}>
      {top === undefined || (top.loading && top.items.length === 0) ? (
        <Loading label={t("common.loading")} />
      ) : top.error && top.items.length === 0 ? (
        <div className="tree-failed">
          <ProblemNotice error={top.error} />
          <Button size="sm" icon="restore" onPress={() => void store.load(from)}>
            {t("common.retry")}
          </Button>
        </div>
      ) : top.items.length === 0 ? (
        panel ? (
          <p className="side-panel-note">{t("content.tree.empty")}</p>
        ) : (
          <div className="card">
            <EmptyState icon="tree" title={t("content.tree.empty")} />
          </div>
        )
      ) : (
        <div className="tree-card" onKeyDownCapture={onKeyDownCapture} onFocus={(e) => (rowFocused(e.target) ? tip.show(e.target) : tip.hide())} onBlur={tip.hide}>
          {panel ? null : (
            // The columns' names, for the eye: each cell says its own in words for assistive technology.
            <div className="tree-head" aria-hidden="true">
              <span className="tree-head-name">{t("content.col.page")}</span>
              <span>{t("content.col.locales")}</span>
              <span>{t("content.col.onSite")}</span>
              <span>{t("content.col.leases")}</span>
              <span />
            </div>
          )}
          <Tree
            ref={treeRef}
            aria-label={panel ? t("content.tree.label") : t("content.tree.title")}
            className="tree"
            expandedKeys={expanded}
            onExpandedChange={(keys) => {
              for (const key of keys) {
                if (expanded.has(key)) continue;
                memory.folded.delete(String(key));
                void store.load(String(key));
              }
              for (const key of expanded) if (!keys.has(key)) memory.folded.add(String(key));
              setExpanded(() => new Set(keys));
            }}
            dragAndDropHooks={dragAndDropHooks}
            data-testid={testId}
          >
            {renderLevel(from)}
          </Tree>
          {/* After the last row and stuck to the lower edge: no row moves as it appears. */}
          {helping || saying ? (
            <div className="tree-foot" ref={footRef}>
              {saying ? (
                <div className="tree-notice" data-testid="tree-notice">
                  {"error" in saying ? (
                    <ProblemNotice error={saying.error} changeset={scope.changeset} says />
                  ) : (
                    <Notice tone="info" testId="move-recorded">
                      <p>
                        {t("content.tree.recorded", { title: saying.title, changeset: saying.changeset.title })}{" "}
                        <Link to="/changesets/$id" params={{ id: saying.changeset.id }}>
                          {t("content.tree.openChangeset")}
                        </Link>
                      </p>
                    </Notice>
                  )}
                  <AriaButton
                    className="icon-button tree-notice-close"
                    aria-label={t("common.close")}
                    onPress={() => {
                      clearNotice();
                      focusRow(saying.id);
                    }}
                  >
                    <Icon name="close" />
                  </AriaButton>
                </div>
              ) : null}
              {helping ? (
                <div className="tree-help" data-testid="tree-help">
                  <p>{cut !== null ? t("content.tree.cutHelp", { title: titleOf(store.node(cut)) }) : t("content.tree.dragHelp")}</p>
                  {cut !== null ? (
                    <Button
                      size="sm"
                      onPress={() => {
                        const was = cut;
                        setCut(null);
                        announce(t("content.tree.cutCancelled"));
                        focusRow(was);
                      }}
                    >
                      {t("common.cancel")}
                    </Button>
                  ) : null}
                </div>
              ) : null}
            </div>
          ) : null}
        </div>
      )}
      {tip.drawn}
      <div role="status" aria-live="polite" className="visually-hidden" data-testid={panel ? "panel-tree-announcer" : "tree-announcer"}>
        {shown ? announcement : ""}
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
        types={pending?.kind === "child" ? underPage(pending.node) : []}
        scope={{ model, site: scope.site, changeset: scope.changeset, locale: scope.locale }}
        parent={childParent}
        heading={pending?.kind === "child" ? t("content.tree.newUnder", { title: pending.node.title ?? t("entry.untitled") }) : t("content.tree.newTop")}
        onCreated={(id) => {
          void store.keep(id);
          onPick?.();
        }}
      />
      <EntryActionDialog
        action={pending?.kind === "action" ? pending.action : null}
        entry={pendingNode?.id ?? ""}
        title={titleOf(pendingNode)}
        changeset={scope.changeset}
        page
        type={pendingNode?.type ?? null}
        onClose={() => setPending(null)}
        onDone={(action, result) => {
          // The next row, the one before it or the page above, for when the deleted one is gone.
          const parent = pendingNode ? (store.find(pendingNode.id)?.parent ?? null) : null;
          const rows = cutOff(parent ?? TOP).items;
          const index = rows.findIndex((n) => n.id === pendingNode?.id);
          const beside = (index < 0 ? undefined : (rows[index + 1] ?? rows[index - 1]))?.id ?? parent;
          const read = client.invalidateQueries({ queryKey: ["content"] });
          announce(t("content.action.done", { title: titleOf(pendingNode) }));
          if (action === "duplicate") {
            const copy = result.entry.id;
            focusRow(copy, Promise.all([read, store.keep(copy)]));
          } else if (action === "delete" && pendingNode) {
            if (pendingNode.id === openId) leave(pendingNode);
            else focusRow(() => (store.node(pendingNode.id) ? pendingNode.id : beside), read);
          } else if (pendingNode) focusRow(pendingNode.id, read);
        }}
      />
    </div>
  );
}

/** One line per page above, so the eye can follow what sits under what. */
function Guides({ depth }: { depth: number }) {
  return depth <= 1 ? null : (
    <span className="tree-guides" aria-hidden="true">
      {Array.from({ length: depth - 1 }, (_, i) => (
        <span key={i} className="tree-guide" />
      ))}
    </span>
  );
}

/** The open page's title as its form has it, with every keystroke, where that is the locale the tree is in. */
function OpenTitle({ id, saved, locale }: { id: string; saved: string; locale: string | null }) {
  const staged = useStaged();
  const typed = useStagedTitle();
  const same = staged?.id === id && (staged.locale === null || staged.locale === locale);
  return <>{same && typed !== null ? typed : saved}</>;
}

/** A small mark at the end of a row, with its meaning in words on hover and for assistive technology. */
function Mark({ icon, words, tone, testId }: { icon: IconName; words: string; tone?: MarkTone | undefined; testId?: string | undefined }) {
  return (
    <span className={`tree-mark${tone ? ` tree-mark-${tone}` : ""}`} title={words} data-testid={testId}>
      <Icon name={icon} />
      <span className="visually-hidden">{words}</span>
    </span>
  );
}

type MarkTone = "shared" | "changeset";

interface RowMark {
  icon: IconName;
  words: PlainKey;
  tone?: MarkTone;
  /** Whether it is an edit: such a page shows in the panel wherever it is in what is read of a long level. */
  edit?: boolean;
  testId?: string;
}

/** What a row marks: an edit in the shared draft, one in the changeset, and a page that isn't on the site, which is all draft. */
function marksOf(node: TreeNode, changeset: string | null): RowMark[] {
  const marks: RowMark[] = [];
  const changed = node.status === "changed" || node.statuses.some((s) => s.status === "changed");
  if (!onSite(node)) marks.push({ icon: "notOnSite", words: "content.tree.notOnSite", edit: true, testId: "tree-off" });
  if (sharedOnly(node, changeset)) marks.push({ icon: "pencil", words: "shared.only", tone: "shared", edit: true, testId: "shared-only" });
  else if (changeset === null) {
    if (changed) marks.push({ icon: "pencil", words: "content.tree.editedShared", tone: "shared", edit: true, testId: "tree-edited" });
  } else if (node.moved || node.visibilityChanged || changed || !onSite(node)) {
    const words = node.moved ? "content.tree.movedHere" : node.visibilityChanged ? "content.tree.visibilityChangedHere" : "content.tree.changedHere";
    marks.push({ icon: "changesets", words, tone: "changeset", edit: true, testId: "tree-changed" });
    if (node.moved && node.visibilityChanged) marks.push({ icon: "lock", words: "content.tree.visibilityChangedHere", tone: "changeset", edit: true });
  }
  return marks;
}

const NONE: ReadonlySet<Key> = new Set();

function rowOf(tree: HTMLElement | null, id: string): HTMLElement | null {
  return tree?.querySelector<HTMLElement>(`[role="row"][data-key="${CSS.escape(id)}"]`) ?? null;
}

/** What scrolls an element, or null when nothing around it does. */
function scrollerOf(el: HTMLElement): HTMLElement | null {
  for (let at = el.parentElement; at; at = at.parentElement) if (at.scrollHeight > at.clientHeight && /auto|scroll/.test(getComputedStyle(at).overflowY)) return at;
  return null;
}

/** The rows in view in a tree that is scrolled down, with how far each is below the top of what scrolls; else null. */
function rowsInView(tree: HTMLElement | null): readonly (readonly [string, number])[] | null {
  const scroller = tree ? scrollerOf(tree) : null;
  if (!tree || !scroller || scroller.scrollTop === 0) return null;
  const box = scroller.getBoundingClientRect();
  return [...tree.querySelectorAll<HTMLElement>('[role="row"][data-key]')].flatMap((row) => {
    const at = row.getBoundingClientRect();
    return at.top >= box.top && at.bottom <= box.bottom ? [[row.dataset["key"] ?? "", at.top - box.top] as const] : [];
  });
}

/** Scrolls so that a row is as far below the top of what scrolls as it was. */
function keepAt(row: HTMLElement, top: number): void {
  const scroller = scrollerOf(row);
  if (scroller) scroller.scrollTop += row.getBoundingClientRect().top - scroller.getBoundingClientRect().top - top;
}

/** Whether the keyboard is on the row itself (a focus the person can see). */
function rowFocused(target: EventTarget): target is HTMLElement {
  return target instanceof HTMLElement && target.getAttribute("role") === "row" && target.matches(":focus-visible");
}

/** Moves a row out from under what is stuck to the tree's lower edge: the browser takes a covered row for one in view. */
function clearOfFoot(row: HTMLElement): void {
  const foot = row.closest(".content-tree")?.querySelector(".tree-foot")?.getBoundingClientRect();
  const at = row.getBoundingClientRect();
  if (foot && at.bottom > foot.top && at.top < foot.bottom) row.scrollIntoView?.({ block: "nearest" });
}

/** Whether all of a row shows in everything it scrolls in. */
export function inView(row: HTMLElement): boolean {
  const at = row.getBoundingClientRect();
  for (let el = row.parentElement; el; el = el.parentElement) {
    if (el.scrollHeight <= el.clientHeight || !/auto|scroll/.test(getComputedStyle(el).overflowY)) continue;
    const box = el.getBoundingClientRect();
    if (at.top < box.top || at.bottom > box.bottom) return false;
  }
  return at.top >= 0 && at.bottom <= window.innerHeight;
}

/**
 * A shortened title in full, beside the row the pointer or the keyboard is on: only where it is shortened. Escape puts
 * it away, and the pointer can go onto it.
 */
function useWholeTitle(): { show: (row: HTMLElement) => void; hide: () => void; drawn: ReactNode } {
  const row = useRef<HTMLElement | null>(null);
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const [title, setTitle] = useState<string | null>(null);
  useEffect(() => () => clearTimeout(timer.current), []);
  const show = useCallback((el: HTMLElement) => {
    clearTimeout(timer.current);
    const text = el.querySelector<HTMLElement>(".tree-title");
    const whole = text !== null && text.scrollWidth > text.clientWidth ? text.textContent : null;
    row.current = el;
    setTitle(null);
    if (whole !== null) timer.current = setTimeout(() => setTitle(whole), 350);
  }, []);
  const hide = useCallback(() => {
    clearTimeout(timer.current);
    timer.current = setTimeout(() => setTitle(null), 120);
  }, []);
  useEffect(() => {
    if (title === null) return;
    const onKey = (e: globalThis.KeyboardEvent) => {
      if (e.key !== "Escape") return;
      // Before the panel's own Escape, which would close it.
      e.preventDefault();
      e.stopPropagation();
      setTitle(null);
    };
    document.addEventListener("keydown", onKey, true);
    return () => document.removeEventListener("keydown", onKey, true);
  }, [title]);
  const drawn = (
    // A Tooltip reads its state from a TooltipTrigger and throws without one, also when it is given isOpen itself.
    // The closing wait is hide's: the trigger's own would still be running when the next title shows, and close that.
    <TooltipTrigger closeDelay={0} isOpen={title !== null} onOpenChange={(open) => (open ? undefined : setTitle(null))}>
      <Tooltip triggerRef={row} placement="right" offset={8} className="tree-tip" {...{ onPointerEnter: () => clearTimeout(timer.current), onPointerLeave: hide }}>
        {title}
      </Tooltip>
    </TooltipTrigger>
  );
  return { show, hide, drawn };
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
  /** The page has an address in this view's layer, and the admin can preview it. */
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
      <AriaButton className="tree-act tree-menu-button" aria-label={t("content.tree.actions", { title })}>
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
              <Icon name="preview" />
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
          {mayRun(access.data, "entries.duplicate") && mayDuplicate(rights) ? (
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
