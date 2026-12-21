import { Link } from "@tanstack/react-router";
import type { CyclePage } from "../api.js";
import { useI18n } from "../i18n/i18n.js";

/** The pages of a loop the core refused (`treeCycle`), each under the next and the last under the first, linked to their editors in the layer. */
export function CyclePages({ pages, changeset }: { pages: readonly CyclePage[]; changeset?: string | null | undefined }) {
  const { t } = useI18n();
  if (pages.length === 0) return null;
  return (
    <ol className="problem-list" data-testid="cycle-pages">
      {pages.map((page) => (
        <li key={page.entry}>
          <Link to="/entries/$id" params={{ id: page.entry }} search={changeset ? { changeset } : {}} className="text-link">
            {page.title ?? t("entry.untitled")}
          </Link>
        </li>
      ))}
    </ol>
  );
}
