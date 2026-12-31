// When a changeset takes an entry, or a language of it, off the site, against when that happens now
// (docs/spec/13-admin.md#changesets), and taking that change out again: the time is set back to what it is outside the changeset,
// which leaves nothing recorded. Whether it can is the core's answer.
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { mayRun, useAccess, useApp } from "../../app.js";
import { ProblemNotice } from "../../components/Problem.js";
import { refreshAfterChange } from "../../components/refresh.js";
import { Button, ConfirmDialog } from "../../components/ui.js";
import { dryRun, confirmed } from "../../confirmation.js";
import { useI18n, type I18n } from "../../i18n/i18n.js";
import type { EntryDiff } from "./decision.js";

type Change = NonNullable<EntryDiff["publishUntil"]>;
type Part = Change["parts"][number];

/** What the change comes to, in a sentence. */
export function endChangeText({ before, after }: Pick<Part, "before" | "after">, { t, dateTime }: Pick<I18n, "t" | "dateTime">): string {
  if (after === null) return before === null ? t("publishUntil.none") : t("publishUntil.change.none", { before: dateTime(before) });
  return before === null ? t("publishUntil.change.set", { after: dateTime(after) }) : t("publishUntil.change", { before: dateTime(before), after: dateTime(after) });
}

const WRITABLE = ["open", "in_review", "approved"];

/** `changeset`: where it can be taken out; null where it is only shown. */
export function PublishUntilChange({ change, entry, changeset }: { change: Change; entry: string; changeset: string | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess().data;
  const client = useQueryClient();
  const [asking, setAsking] = useState<Part | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const may = changeset !== null && mayRun(access, "entries.setPublishUntil");
  const state = useQuery({ queryKey: ["changeset", changeset, "get"], queryFn: () => api.call("changesets.get", { changeset: changeset! }), enabled: may, staleTime: 30_000 }).data?.state;
  const canTakeOut = may && state !== undefined && WRITABLE.includes(state);
  const takeOut = async (part: Part) => {
    setBusy(true);
    setError(null);
    try {
      const input = { entry, publishUntil: part.before, ...(part.locale ? { locales: [part.locale] } : {}), changeset: changeset! };
      const { token } = await dryRun(api, "entries.setPublishUntil", input);
      await api.call("entries.setPublishUntil", input, confirmed(token));
      await refreshAfterChange(client, changeset);
    } catch (refused) {
      setError(refused);
    } finally {
      setBusy(false);
    }
  };
  return (
    <div className="review-visibility" data-testid="review-publish-until">
      {change.parts.map((part) => (
        <div key={part.locale ?? ""} className="review-end">
          <p>
            <span className="badge badge-publishUntil">{t("change.publishUntil")}</span>
            {part.locale ? <span className="muted"> ({i18n.languageName(part.locale)})</span> : null} {endChangeText(part, i18n)}
          </p>
          {canTakeOut ? (
            <Button size="sm" onPress={() => setAsking(part)} isDisabled={busy} {...(part.locale ? { "aria-label": `${t("end.takeOut")} ${i18n.languageName(part.locale)}` } : {})} data-testid="end-take-out">
              {t("end.takeOut")}
            </Button>
          ) : null}
        </div>
      ))}
      {error === null ? null : <ProblemNotice error={error} />}
      <ConfirmDialog isOpen={asking !== null} onOpenChange={(open) => (open ? undefined : setAsking(null))} title={t("end.takeOut.title")} confirmLabel={t("end.takeOut.confirm")} onConfirm={() => (asking === null ? undefined : void takeOut(asking))}>
        <p>{asking === null ? null : asking.before === null ? t("end.takeOut.none") : t("end.takeOut.before", { when: i18n.dateTime(asking.before) })}</p>
        {state === "approved" ? <p>{t("end.takeOut.approved")}</p> : null}
      </ConfirmDialog>
    </div>
  );
}
