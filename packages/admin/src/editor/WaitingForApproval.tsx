// What an entry in a changeset that waits for approval, or has it, says over the bar (docs/spec/13-admin.md#where-edits-go): who
// asked or approved and since when, what editing does meanwhile, and the way to the review. It says what `changesets.get` says.
import { Link } from "@tanstack/react-router";
import { useAccess, useAdminClient, useIsMe } from "../app.js";
import { Icon } from "../components/icons.js";
import { RelativeTime } from "../components/ui.js";
import { useWorkingChangeset } from "../components/WorkingIn.js";
import { useI18n } from "../i18n/i18n.js";
import { actorWithClient, type ActorLike } from "../model/review.js";

export interface Approval {
  state: "waiting" | "approved";
  /** Who asked, or who approved last. */
  by: ActorLike;
  at: string;
  /** The person asked themselves. */
  mine: boolean;
}

/** The changeset's approval, for the entry open in it; null while nobody was asked, or outside a changeset. */
export function useApproval(changeset: string | null): Approval | null {
  const { data } = useWorkingChangeset();
  const isMe = useIsMe();
  const known = !useAccess().isPending;
  if (!known || changeset === null || !data || data.id !== changeset || (data.state !== "in_review" && data.state !== "approved")) return null;
  const asked = data.review?.requested ?? null;
  const mine = asked !== null && isMe(asked.by);
  if (data.state === "in_review") return asked ? { state: "waiting", by: asked.by, at: asked.at, mine } : null;
  const approved = data.review?.approvals?.filter((a) => a.current).at(-1);
  return approved ? { state: "approved", by: approved.by, at: approved.at, mine } : null;
}

/** `link`: the way to the review is here (the bar's main action isn't it). */
export function ApprovalNote({ changeset, canWrite, link = true }: { changeset: string; canWrite: boolean; link?: boolean }) {
  const i18n = useI18n();
  const { t, rich } = i18n;
  const approval = useApproval(changeset);
  const adminClient = useAdminClient();
  const reviews = useAccess().data?.approve === true;
  if (approval === null) return null;
  const { state, mine } = approval;
  const when = <RelativeTime value={approval.at} />;
  return (
    <div className="editor-note approval-note" data-testid="approval-note" data-state={state}>
      <Icon name={state === "approved" ? "check" : "review"} />
      <p className="editor-note-text">
        <span>
          <strong className="editor-note-title">
            {state === "waiting" && mine ? rich("approval.asked", { when }) : rich(state === "approved" ? "approval.approved" : "approval.askedBy", { who: actorWithClient(approval.by, i18n, adminClient), when })}
          </strong>{" "}
          {canWrite ? t(state === "approved" ? "approval.editDrops" : "approval.editGoesOn") : null}
        </span>
      </p>
      {link ? (
        <Link to="/changesets/$id" params={{ id: changeset }} className="button button-secondary button-sm" data-testid="approval-review">
          {t(mine ? "approval.seeRequest" : reviews && state === "waiting" ? "approval.review" : "approval.open")}
        </Link>
      ) : null}
    </div>
  );
}
