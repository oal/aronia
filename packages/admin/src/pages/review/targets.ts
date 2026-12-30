// What the frames are asked to show of the selected entry: its changed fields and blocks outlined on each side, the current
// change stronger, and where each side goes to show it. Works from what changesets.diff says; holds no rule.
import { useMemo } from "react";
import { MAX_OUTLINE_BLOCKS, type OutlineBlock, type OutlineSet } from "../../editor/preview/link.js";
import { useI18n } from "../../i18n/i18n.js";
import { outlineBlocks, outlineWindow, type EntryChange } from "../../model/changes.js";
import type { EntryDiff } from "../changeset/decision.js";
import { changedPathsOf } from "../compare/published.js";
import type { CompareSide } from "../compare/scroll.js";
import type { ReviewRow } from "./entries.js";

export interface Target {
  entry: string;
  path?: string;
  block?: OutlineBlock;
}

/** Where each side goes for a change: its block where it has one, else its field, else the entry. */
export function changeTargets(entry: string | null, current: EntryChange | null): Record<CompareSide, Target | null> {
  if (entry === null) return { before: null, after: null };
  const target = (path: string | undefined, block?: OutlineBlock): Target => ({ entry, ...(path ? { path } : {}), ...(block ? { block } : {}) });
  if (current === null) return { before: target(undefined), after: target(undefined) };
  if (current.kind !== "block" && current.kind !== "tableRow") return { before: target(current.path), after: target(current.path) };
  return {
    before: target(current.beforeComponent ?? current.path, current.scrollBefore ?? current.before),
    after: target(current.afterComponent ?? current.path, current.scrollAfter ?? current.after),
  };
}

/**
 * The outlines: the selected entry's changed fields, and its changed blocks inside the rich-text fields, labelled with its
 * type and the title it has on that side. Null for none.
 */
export function useOutlines({ on, row, isNew, diff, changes, current, titleBefore }: { on: boolean; row: Pick<ReviewRow, "id" | "name" | "typeName"> | null; /** The whole page is new. */ isNew: boolean; diff: EntryDiff | undefined; changes: readonly EntryChange[]; current: string | null; titleBefore: string | null }): Record<CompareSide, OutlineSet> | null {
  const { t } = useI18n();
  return useMemo(() => {
    if (!on || row === null) return null;
    if (diff !== undefined && isNew) {
      // Everything on a new page is new, which its label says once: only the change the person is on is outlined.
      const at = changes.find((c) => c.key === current)?.path;
      const label = t("compare.outline.new", { type: row.typeName, title: row.name });
      return { before: { entries: [], style: "dashed", labels: {} }, after: { entries: [{ entry: row.id, paths: at ? [at] : [], ...(at ? { currentPath: at } : {}) }], style: "solid", labels: { [row.id]: label } } };
    }
    const blocks = outlineBlocks(diff ? changes : [], current);
    const changed = diff ? changedPathsOf(diff) : undefined;
    // A rich-text change with blocks or components names them instead of its whole field: a field with a one-sided block gets
    // no field outline on the side that lacks it, and a component gets its own address (`body[k:q]`).
    const covered = [...new Set(changes.filter((c) => c.kind === "block" || c.kind === "tableRow").map((c) => c.path))];
    const side = (own: OutlineBlock[], components: string[], at: number | undefined, component: string | undefined) => {
      const window = outlineWindow(own, at, MAX_OUTLINE_BLOCKS);
      return {
        entry: row.id,
        ...(changed !== undefined ? { paths: [...changed], coveredPaths: covered } : {}),
        ...(components.length > 0 ? { componentPaths: components } : {}),
        ...(window.items.length > 0 ? { blocks: window.items } : {}),
        ...(window.current !== undefined ? { current: window.current } : {}),
        ...(component !== undefined ? { currentPath: component } : {}),
      };
    };
    return {
      before: { entries: [side(blocks.before, blocks.beforeComponents, blocks.currentBefore, blocks.currentComponentBefore)], style: "dashed", labels: { [row.id]: titleBefore ? `${row.typeName}: ${titleBefore}` : row.typeName } },
      after: { entries: [side(blocks.after, blocks.afterComponents, blocks.currentAfter, blocks.currentComponentAfter)], style: "solid", labels: { [row.id]: `${row.typeName}: ${row.name}` } },
    };
  }, [on, row, isNew, diff, changes, current, titleBefore, t]);
}
