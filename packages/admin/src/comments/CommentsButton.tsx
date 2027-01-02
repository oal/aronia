// The bar's way to the comments (docs/spec/15-comments.md#in-the-admin): how many are open on the page, and the tab that lists them. On a
// phone it is in the "…" menu, as the panel's button leads there too.
import { MenuItem } from "react-aria-components";
import { Icon } from "../components/icons.js";
import { useI18n } from "../i18n/i18n.js";
import { useComments } from "./CommentsProvider.js";
import { mayBeFixed } from "./model.js";

export function CommentsButton() {
  const { t, number } = useI18n();
  const comments = useComments();
  if (comments === null || comments.staged === null) return null;
  const count = comments.page.filter(mayBeFixed).length;
  return (
    <button type="button" className="bar-button bar-comments" aria-label={t("comments.bar", { count })} title={t("comments.tab")} aria-expanded={comments.tabShown} aria-controls="panel" onClick={comments.toggleTab} data-testid="comments-button">
      <Icon name="comment" />
      {count > 0 ? <span className="bar-comments-count">{number(count)}</span> : null}
    </button>
  );
}

export function CommentsMenuItem() {
  const { t, number } = useI18n();
  const comments = useComments();
  if (comments === null || comments.staged === null) return null;
  const count = comments.page.filter(mayBeFixed).length;
  return (
    <MenuItem id="comments" className="menu-item" textValue={t("comments.tab")} aria-label={t("comments.bar", { count })} onAction={comments.toggleTab} data-testid="comments-menu">
      <Icon name="comment" />
      {t("comments.tab")}
      {count > 0 ? <span className="tab-number">{number(count)}</span> : null}
    </MenuItem>
  );
}
