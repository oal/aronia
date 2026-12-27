// What the person must know about the open entry (docs/spec/13-admin.md#notes). Over the bar, whatever has the stage: someone
// else's edits here, work that moved into a changeset, conflicts, and what isn't saved. At the top of the form, what is
// always so of the entry: that it can only be read, or that its site has no preview.
import { Link } from "@tanstack/react-router";
import type { ReactNode } from "react";
import { throughAgent, useAdminClient, useSite } from "../app.js";
import { Icon } from "../components/icons.js";
import { Button, Notice } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import type { FormModel, TypeDef } from "../model/form.js";
import { siteLabelOf } from "../model/site.js";
import { holderName, type LeaseState } from "./lease.js";
import { UnsavedNotice } from "./leave.js";
import { MarkersNotice } from "./markers.js";
import type { EditorSession } from "./session.js";

export function StripNotices({
  lease,
  onTakeOver,
  movedTo,
  onDismissMoved,
  session,
  model,
  type,
}: {
  lease: LeaseState;
  onTakeOver: () => void;
  /** The changeset a review request moved the shared draft into before it stopped. */
  movedTo: { id: string; title: string } | null;
  onDismissMoved: () => void;
  session: EditorSession;
  model: FormModel;
  type: TypeDef;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const adminClient = useAdminClient();
  const agent = lease.holder ? throughAgent(lease.holder.actor, adminClient) : false;
  const name = lease.holder ? holderName(lease.holder, t, adminClient) : t("lease.someone");
  const leasedBy = session.warnings.filter((w) => w.code === "leasedBy");
  return (
    <>
      {lease.status === "other" && lease.holder ? (
        <EditorNote
          agent={agent}
          testId="lease-other"
          title={t("lease.other.title", { name })}
          text={t("lease.other.text")}
          action={
            <Button variant="primary" size="sm" onPress={onTakeOver}>
              {t("lease.takeOver")}
            </Button>
          }
        />
      ) : null}
      {lease.status === "takenOver" ? (
        <EditorNote
          agent={agent}
          testId="lease-taken"
          title={t("lease.taken.title", { name })}
          text={t("lease.taken.text")}
          action={
            <Button variant="primary" size="sm" onPress={onTakeOver}>
              {t("lease.takeBack")}
            </Button>
          }
        />
      ) : null}
      {movedTo ? (
        <Notice tone="info" role="status" testId="editor-moved" title={t("editor.moved.title")}>
          <p>
            {i18n.rich("editor.moved.text", {
              changeset: (
                <Link to="/changesets/$id" params={{ id: movedTo.id }} search={{}}>
                  {movedTo.title}
                </Link>
              ),
            })}
          </p>
          <div className="buttons">
            <Button onPress={onDismissMoved} data-testid="editor-moved-dismiss">
              {t("editor.moved.dismiss")}
            </Button>
          </div>
        </Notice>
      ) : null}
      {leasedBy.length > 0 && lease.status === "mine" ? (
        <Notice tone="warning" testId="leased-by">
          {leasedBy.map((w, i) => (
            <p key={i}>{w.message}</p>
          ))}
        </Notice>
      ) : null}
      <MarkersNotice count={session.markers.length} />
      <UnsavedNotice session={session} model={model} type={type} />
    </>
  );
}

/** At the top of the form: why it can only be read (`reads`), and a site without a preview address here. */
export function FormNotices({ reads, noPreviewOn }: { reads: "shared" | "outside" | "none" | null; noPreviewOn: string | null }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { sites } = useSite();
  return (
    <>
      {reads === "shared" ? (
        // A shared entry the person's grants don't cover (a grant limited to a site never does): sys.rights says so.
        <Notice tone="info" title={t("editor.sharedReadOnly")} testId="editor-shared-read-only">
          <p>{t("editor.sharedReadOnlyText")}</p>
        </Notice>
      ) : reads === "outside" ? (
        <Notice tone="info" title={t("editor.outsideLimits")} testId="editor-outside-limits">
          <p>{t("editor.outsideLimitsText")}</p>
        </Notice>
      ) : reads === "none" ? (
        <Notice tone="info" title={t("editor.noWrite")} />
      ) : null}
      {noPreviewOn !== null ? (
        <Notice tone="info" title={t("editor.noPreview", { site: siteLabelOf(sites, noPreviewOn, i18n.lang) })} testId="editor-no-preview">
          <p>{t("editor.noPreviewText", { site: siteLabelOf(sites, noPreviewOn, i18n.lang), key: `Aronia:Sites:${noPreviewOn}:PreviewUrl` })}</p>
        </Notice>
      ) : null}
    </>
  );
}

/**
 * A note above the form about someone else's work here (their lease, taken over): a person's as an attention notice;
 * an agent's neutral, its spark and name carrying it (13, Look and layout).
 */
function EditorNote({ agent, title, text, action, testId }: { agent: boolean; title: string; text: string; action: ReactNode; testId: string }) {
  if (!agent) {
    return (
      <Notice tone="warning" role="alert" testId={testId} title={title}>
        <p>{text}</p>
        <div className="buttons">{action}</div>
      </Notice>
    );
  }
  return (
    <div className="editor-note" role="alert" data-testid={testId}>
      <Icon name="spark" className="agent-spark" />
      <div className="editor-note-text">
        <p className="editor-note-title">{title}</p>
        <p>{text}</p>
      </div>
      {action}
    </div>
  );
}

