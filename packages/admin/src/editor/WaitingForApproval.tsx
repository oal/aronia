// What an entry in a changeset that waits for approval, has it, or was sent back says over the bar
// (docs/spec/13-admin.md#where-edits-go): who asked, approved or sent it back (and what they said) and since when, what editing does meanwhile, and the way to the review. It says what `changesets.get` says.
import { Link } from "@tanstack/react-router";
import { useAccess, useAdminClient, useIsMe } from "../app.js";
import { Icon } from "../components/icons.js";
import { RelativeTime } from "../components/ui.js";
import { useWorkingChangeset } from "../components/WorkingIn.js";
import { useI18n } from "../i18n/i18n.js";
import { actorWithClient, returnedOf, type ActorLike } from "../model/review.js";

export interface Approval {
  state: "waiting" | "approved" | "returned";
  /** Who asked, who approved last, or who sent it back. */
  by: ActorLike;
  at: string;
  /** The person asked themselves. */
  mine: boolean;
  /** What they said as they sent it back. */
  comment: string | null;
}

/** The changeset's approval, for the entry open in it; null while nobody was asked, once it is scheduled or finished, or outside a changeset. */
export function useApproval(changeset: string | null): Approval | null {
  const { data } = useWorkingChangeset();
  const isMe = useIsMe();
  const known = !useAccess().isPending;
  if (!known || changeset === null || !data || data.id !== changeset) return null;
  const asked = data.review?.requested ?? null;
  const mine = asked !== null && isMe(asked.by);
  const returned = returnedOf(data);
  if (returned) return { state: "returned", by: returned.by, at: returned.at, mine, comment: returned.comment };
  if (data.state === "in_review") return asked ? { state: "waiting", by: asked.by, at: asked.at, mine, comment: null } : null;
  if (data.state !== "approved") return null;
  const approved = data.review?.approvals?.filter((a) => a.current).at(-1);
  return approved ? { state: "approved", by: approved.by, at: approved.at, mine, comment: null } : null;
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
      <Icon name={state === "approved" ? "check" : state === "returned" ? "pencil" : "review"} />
      <p className="editor-note-text">
        <span>
          <strong className="editor-note-title">
            {state === "waiting" && mine ? rich("approval.asked", { when }) : rich(state === "approved" ? "approval.approved" : state === "returned" ? "approval.returned" : "approval.askedBy", { who: actorWithClient(approval.by, i18n, adminClient), when })}
          </strong>{" "}
          {canWrite && state !== "returned" ? t(state === "approved" ? "approval.editDrops" : "approval.editGoesOn") : null}
        </span>
        {approval.comment ? (
          <q className="approval-comment" data-testid="approval-comment">
            {approval.comment}
          </q>
        ) : null}
      </p>
      {link ? (
        <Link to="/changesets/$id" params={{ id: changeset }} className="button button-secondary button-sm" data-testid="approval-review">
          {t(state === "returned" ? "approval.open" : mine ? "approval.seeRequest" : reviews && state === "waiting" ? "approval.review" : "approval.open")}
        </Link>
      ) : null}
    </div>
  );
}
