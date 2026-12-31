// Who can approve something (docs/spec/09-security.md#who-can-approve), in words. The core says who: a few names, how many
// there are besides the person, and whether they can themselves (changesets.get's `review.approvers`, entries.approvers).
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useI18n, type I18n } from "../i18n/i18n.js";
import { Notice } from "./ui.js";

export type Approvers = NonNullable<AuthoringResult<"entries.approvers">["approvers"]>;

/** Nobody can approve it, so asking would lead nowhere. */
export function nobodyCan({ count, you }: Approvers): boolean {
  return count === 0 && !you;
}

/** "Kari Nord, Ola Berg, 2 others or you": null for nobody, and where no one has a name to give. */
export function whoCan({ names, count, you }: Approvers, { t, listOr }: Pick<I18n, "t" | "listOr">): string | null {
  if (names.length === 0) return null;
  const rest = count - names.length;
  return listOr([...names, ...(rest > 0 ? [t("approvers.others", { count: rest })] : []), ...(you ? [t("approvers.you")] : [])]);
}

/** The whole sentence. */
export function approversText(approvers: Approvers, i18n: Pick<I18n, "t" | "listOr">): string {
  const { t } = i18n;
  const who = whoCan(approvers, i18n);
  if (who !== null) return t("approvers.can", { who });
  if (approvers.count > 0) return t(approvers.you ? "approvers.someOrYou" : "approvers.some", { count: approvers.count });
  return t(approvers.you ? "approvers.onlyYou" : "approvers.none");
}

/** In a dialog for asking for approval. Nothing while it isn't known or there is nothing to approve; it is said when it comes. */
export function ApproversLine({ approvers }: { approvers: Approvers | null | undefined }) {
  const i18n = useI18n();
  return (
    <div role="status" className="approvers" data-testid="approvers">
      {!approvers ? null : nobodyCan(approvers) ? (
        <Notice tone="warning" testId="approvers-none">
          <p>{approversText(approvers, i18n)}</p>
        </Notice>
      ) : (
        <>
          <p>{approversText(approvers, i18n)}</p>
          {approvers.names.length === 0 && approvers.count > 0 ? <p className="muted">{i18n.t("approvers.nameless", { count: approvers.count })}</p> : null}
        </>
      )}
    </div>
  );
}
