// What changed since a changeset was last reviewed, in a sentence or two, and the choice to see only that or everything
// (docs/spec/13-admin.md#comparing-on-the-pages-m24). Presentational.
import { ToggleButton, ToggleButtonGroup } from "react-aria-components";
import { useI18n } from "../../i18n/i18n.js";
import { actorName } from "../../model/review.js";
import type { SinceShow } from "../compare/search.js";
import type { SinceReview } from "./since.js";

export function SinceNote({ since, onShow }: { since: SinceReview; onShow: (show: SinceShow) => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const when = i18n.dateTime(since.at);
  const who = actorName(since.by, i18n);
  const approved = since.kind === "approved";
  const lead = since.mine ? t(approved ? "since.approved.you" : "since.rejected.you", { when }) : t(approved ? "since.approved.other" : "since.rejected.other", { who, when });
  const { changed, removed } = since;
  return (
    <div className="review-since" data-show={since.show} data-testid="review-since">
      <p>
        {lead}{" "}
        {since.same ? t("since.nothing") : changed.size > 0 ? t("since.changed", { count: changed.size }) : removed.length > 0 ? null : t("since.unsure")}
        {removed.length > 0 ? ` ${t("since.removed", { titles: i18n.list(removed.map((e) => e.title ?? t("since.anEntry"))) })}` : null}
      </p>
      {changed.size > 0 ? (
        <ToggleButtonGroup
          className="review-side-choice review-since-choice"
          aria-label={t("since.show")}
          selectionMode="single"
          disallowEmptySelection
          selectedKeys={[since.show]}
          onSelectionChange={(keys) => {
            const next = keys.has("changed") ? "changed" : "all";
            if (next !== since.show) onShow(next);
          }}
        >
          <ToggleButton id="changed" className="review-side-button" data-testid="since-changed">
            {t("since.show.changed")}
          </ToggleButton>
          <ToggleButton id="all" className="review-side-button" data-testid="since-all">
            {t("since.show.all")}
          </ToggleButton>
        </ToggleButtonGroup>
      ) : null}
    </div>
  );
}
