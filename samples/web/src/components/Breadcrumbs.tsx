import type { EntryStub } from "@aronia-cms/client";
import { wordsOf } from "../i18n";

/** The page's ancestors, root first (the resolve's `breadcrumbs`). */
export function Breadcrumbs({ crumbs, locale }: { crumbs: readonly EntryStub[]; locale: string }) {
  if (crumbs.length === 0) return null;
  return (
    <nav className="breadcrumbs" aria-label={wordsOf(locale).breadcrumbs}>
      <ol>
        {crumbs.map((crumb) => (
          <li key={crumb.id}>{crumb.sys.url ? <a href={crumb.sys.url}>{crumb.sys.title}</a> : crumb.sys.title}</li>
        ))}
      </ol>
    </nav>
  );
}
