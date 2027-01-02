// The panel's Comments tab (docs/spec/15-comments.md#in-the-admin): the open comments of the chosen site or of this page, by page. A row
// opens its page with the thread; the ticks say which go to an agent, from the button at the foot.
import { ToggleButton, ToggleButtonGroup, Checkbox as AriaCheckbox } from "react-aria-components";
import { useSite } from "../app.js";
import { isMac } from "../components/CommandPalette.js";
import { Icon } from "../components/icons.js";
import { ProblemNotice } from "../components/Problem.js";
import { Badge, Button, CheckboxField, EmptyState, RelativeTime } from "../components/ui.js";
import { useMediaQuery } from "../editor/preview/layout.js";
import { useI18n } from "../i18n/i18n.js";
import { actorName } from "../model/review.js";
import { AskAssistant, useCopyForAgent, useFixingAssistant } from "./AskFix.js";
import { rowId, useComments, type Scope } from "./CommentsProvider.js";
import { useFixedIn } from "./CommentThread.js";
import { byEntry, mayBeFixed, waitsForPerson, type Comment } from "./model.js";

/** The keys that start a comment, as people write them and as assistive technology reads them. */
export function commentKeys(): { shown: string; aria: string } {
  return isMac() ? { shown: "⌘⌥M", aria: "Meta+Alt+M" } : { shown: "Ctrl+Alt+M", aria: "Control+Alt+M" };
}

export function CommentsTab({ shown }: { shown: boolean }) {
  const { t } = useI18n();
  const comments = useComments();
  const { allSites } = useSite();
  const touch = useMediaQuery("(pointer: coarse)");
  if (comments === null) return null;
  const { scope, listed, mayWrite, staged, site } = comments;
  const error = scope === "site" ? site.error : comments.pageError;
  const pending = scope === "site" ? site.isPending : comments.pagePending;
  const scopes: readonly { id: Scope; label: string }[] = [
    { id: "site", label: t(allSites ? "comments.scope.sites" : "comments.scope.site") },
    { id: "page", label: t("comments.scope.page") },
  ];
  return (
    <section className="comments-tab" aria-label={t("comments.tab")} data-testid="comments-tab" hidden={!shown}>
      {staged !== null ? (
        <div className="comments-head">
          <ToggleButtonGroup
            className="comments-scope"
            aria-label={t("comments.scope")}
            selectionMode="single"
            disallowEmptySelection
            selectedKeys={[scope]}
            onSelectionChange={(keys) => {
              const next = scopes.find((s) => keys.has(s.id));
              if (next) comments.setScope(next.id);
            }}
          >
            {scopes.map((s) => (
              <ToggleButton key={s.id} id={s.id} className="comments-scope-part" data-testid={`comments-scope-${s.id}`}>
                {s.label}
              </ToggleButton>
            ))}
          </ToggleButtonGroup>
          {mayWrite ? (
            <Button
              size="sm"
              icon="comment"
              onPress={() => {
                comments.begin(null);
                comments.makeWay();
              }}
              data-testid="comments-on-page"
            >
              {t("comments.onPage")}
            </Button>
          ) : null}
        </div>
      ) : null}
      {error ? (
        <div className="comments-says">
          <ProblemNotice error={error}>
            <Button size="sm" onPress={() => void comments.wrote(null)}>
              {t("common.retry")}
            </Button>
          </ProblemNotice>
        </div>
      ) : pending ? (
        <p className="comments-says muted" role="status">
          {t("common.loading")}
        </p>
      ) : listed.length === 0 ? (
        <EmptyState icon="comment" title={t("comments.none")}>
          <p>{!mayWrite ? t("comments.none.read") : touch ? t("comments.none.tap") : t("comments.none.write", { keys: commentKeys().shown })}</p>
        </EmptyState>
      ) : (
        <CommentList comments={listed} />
      )}
      {scope === "site" && site.more && !error ? (
        <Button className="comments-more" size="sm" variant="quiet" isPending={site.isLoadingMore} onPress={site.more}>
          {t("comments.more")}
        </Button>
      ) : null}
      {staged !== null && !pending && !error ? (
        <div className="comments-show">
          <CheckboxField isSelected={comments.marks} onChange={comments.setMarks}>
            {t("comments.show")}
          </CheckboxField>
        </div>
      ) : null}
      {mayWrite && listed.some(mayBeFixed) ? <Foot picked={comments.picked} /> : null}
    </section>
  );
}

function CommentList({ comments }: { comments: readonly Comment[] }) {
  const { t } = useI18n();
  return (
    <>
      {byEntry(comments).map(({ entry, comments: rows }) => (
        <div key={entry.id} className="comments-group">
          <h2 id={`comments-of-${entry.id}`}>{entry.title ?? t("entry.untitled")}</h2>
          <ul aria-labelledby={`comments-of-${entry.id}`}>
            {rows.map((comment) => (
              <Row key={comment.id} comment={comment} />
            ))}
          </ul>
        </div>
      ))}
    </>
  );
}

function Row({ comment }: { comment: Comment }) {
  const i18n = useI18n();
  const { t } = i18n;
  const comments = useComments()!;
  const fixedIn = useFixedIn()(comment);
  const waits = waitsForPerson(comment);
  const replies = comment.replies?.length ?? 0;
  const on = comments.chosen === comment.id;
  return (
    <li className="comment-row" data-on={on ? "" : undefined} data-testid="comment-row" data-comment={comment.id}>
      {comments.mayWrite ? (
        <AriaCheckbox className="checkbox" aria-label={t("comments.pick", { comment: comment.body })} isSelected={comments.ticked(comment)} isDisabled={!mayBeFixed(comment)} onChange={(next) => comments.tick(comment.id, next)}>
          <span className="checkbox-box" aria-hidden="true">
            <Icon name="check" />
          </span>
        </AriaCheckbox>
      ) : null}
      <button id={rowId(comment.id)} type="button" className="comment-open" aria-current={on ? "true" : undefined} onClick={() => comments.open(comment)}>
        <span className="comment-open-text">{comment.body}</span>
        <span className="comment-open-by">
          {actorName(comment.author, i18n)}, <RelativeTime value={comment.createdAt} />
          {replies > 0 ? `, ${t("comments.replies", { count: replies })}` : ""}
        </span>
        {fixedIn !== null ? (
          <Badge tone="changeset">{fixedIn}</Badge>
        ) : waits !== null ? (
          <Badge tone="accent">{t("comments.needsYou", { who: waits.author.client ?? actorName(waits.author, i18n) })}</Badge>
        ) : null}
      </button>
    </li>
  );
}

function Foot({ picked }: { picked: readonly Comment[] }) {
  const { t } = useI18n();
  const assistant = useFixingAssistant();
  const { copy, byHand } = useCopyForAgent();
  const none = picked.length === 0;
  return (
    <div className="comments-foot">
      {byHand}
      {assistant ? <AskAssistant assistant={assistant} comments={picked} label={none ? t("comments.choose") : t("comments.askAssistant", { count: picked.length })} variant="primary" /> : null}
      {assistant && none ? null : (
        <Button variant={assistant ? "secondary" : "primary"} {...(none ? {} : { icon: "copy" as const })} isDisabled={none} onPress={() => void copy(picked)} data-testid="comments-copy">
          {none ? t("comments.choose") : t("comments.copyCount", { count: picked.length })}
        </Button>
      )}
      <p className="comments-note">{t("comments.fixNote")}</p>
    </div>
  );
}
