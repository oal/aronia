// The compare route's drawer (M24, docs/spec/13-admin.md#comparing-on-the-pages-m24): the selected entry's field changes
// below the frames, as the changeset's page shows them, folded to its heading on request, with the entry's Reviewed tick.
// Open, it has a fixed height of its own (its changes scroll inside), so the frames keep their size from entry to entry.
// Holds no rule.
import type { ReactNode, Ref, UIEventHandler } from "react";
import { CheckboxField } from "../../components/ui.js";
import { Icon } from "../../components/icons.js";
import { useI18n } from "../../i18n/i18n.js";
import type { TickWording } from "./CompareRail.js";

export interface CompareDrawerProps {
  title: string;
  type: string;
  open: boolean;
  onOpen: (open: boolean) => void;
  reviewed: boolean;
  /** Reviewed (the default) or Looked at, for a published changeset. */
  wording?: TickWording;
  onReviewed: (reviewed: boolean) => void;
  /** The scrolling drawer itself (the compare route scrolls it to the current change). */
  scrollRef?: Ref<HTMLElement>;
  onScroll?: UIEventHandler<HTMLElement>;
  children: ReactNode;
}

export function CompareDrawer({ title, type, open, onOpen, reviewed, wording = "reviewed", onReviewed, scrollRef, onScroll, children }: CompareDrawerProps) {
  const { t } = useI18n();
  return (
    <section className="compare-drawer" ref={scrollRef} onScroll={onScroll} data-open={open ? "true" : undefined} aria-labelledby="compare-drawer-heading" data-testid="compare-drawer">
      <header className="compare-drawer-head">
        <h2 id="compare-drawer-heading" className="compare-drawer-title">
          <button type="button" id="compare-drawer-toggle" className="compare-drawer-toggle" aria-expanded={open} aria-controls="compare-drawer-body" onClick={() => onOpen(!open)} data-testid="compare-drawer-toggle">
            <Icon name={open ? "chevronDown" : "chevronRight"} />
            {t("compare.drawer.title", { title })}
          </button>
        </h2>
        <span className="chip">{type}</span>
        <span className="compare-drawer-tick">
          <CheckboxField isSelected={reviewed} onChange={onReviewed}>
            {t(wording === "looked" ? "compare.looked" : "compare.reviewed")}
          </CheckboxField>
        </span>
      </header>
      <div id="compare-drawer-body" className="compare-drawer-body" hidden={!open}>
        {children}
      </div>
    </section>
  );
}
