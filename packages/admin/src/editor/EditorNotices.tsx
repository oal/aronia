// What the person must know about the open entry (docs/spec/13-admin.md#notes). Over the bar, whatever has the stage: someone
// else's edits here, conflicts, and what isn't saved. At the top of the form, what is
// always so of the entry: that it can only be read, or that its site has no preview.
import { useQuery } from "@tanstack/react-query";
import type { ReactNode } from "react";
import { throughAgent, useAdminClient, useApp, useSite } from "../app.js";
import { Icon } from "../components/icons.js";
import { Button, Notice } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import type { FormModel, TypeDef } from "../model/form.js";
import { siteLabelOf } from "../model/site.js";
import type { CameFrom, ClosedBy } from "../model/keptText.js";
import { holderName, type LeaseState } from "./lease.js";
import { UnsavedNotice } from "./leave.js";
import { MarkersNotice } from "./markers.js";
import type { FocusRequest } from "./preview/link.js";
import type { FormSaving } from "./saving.js";
import type { EditorSession } from "./session.js";

export function StripNotices({
  lease,
  onTakeOver,
  session,
  saving,
  model,
  type,
  from,
  carrying = false,
  mayWrite = true,
  onDismissFrom,
}: {
  lease: LeaseState;
  onTakeOver: () => void;
  session: EditorSession;
  saving: Pick<FormSaving, "offline" | "unsaved">;
  model: FormModel;
  type: TypeDef;
  /** The changeset that closed before what was typed here was saved, and whether the draft it went on in is a new one. */
  from: Carried | null;
  /** It is on its way there: nothing the person has to fix. */
  carrying?: boolean;
  /** Whether the person may write this draft at all. */
  mayWrite?: boolean;
  onDismissFrom: () => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const adminClient = useAdminClient();
  const agent = lease.holder ? throughAgent(lease.holder.actor, adminClient) : false;
  const name = lease.holder ? holderName(lease.holder, t, adminClient) : t("lease.someone");
  // (What it says is about the shared draft: for text that went on elsewhere, the ordinary notices say it.)
  const waits: CarriedWaits = from === null || SAYS[from.from.by] !== undefined || !saving.unsaved ? null : !mayWrite ? { for: "right" } : lease.status === "other" || lease.status === "takenOver" ? { for: "lease", name } : null;
  // Refused for what the note on the text already says.
  const told = waits !== null && session.conflictList().length === 0 && session.heldAt().every((h) => h.refusal.reason === (waits.for === "right" ? "missingPermission" : "draftLeased"));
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
      {leasedBy.length > 0 && lease.status === "mine" ? (
        <Notice tone="warning" testId="leased-by">
          {leasedBy.map((w, i) => (
            <p key={i}>{w.message}</p>
          ))}
        </Notice>
      ) : null}
      {saving.offline ? (
        <div className="editor-note" role="status" data-testid="editor-offline">
          <Icon name="alert" />
          <p className="editor-note-text">
            <strong className="editor-note-title">{t("editor.save.offline")}</strong>
            <span>{t("editor.save.offlineText")}</span>
          </p>
        </div>
      ) : null}
      {from === null ? null : <CarriedNotice from={from.from} fresh={from.fresh} saved={!saving.unsaved} waits={waits} onClose={onDismissFrom} />}
      <MarkersNotice markers={session.markers} />
      {carrying || told ? null : <UnsavedNotice session={session} model={model} type={type} />}
    </>
  );
}

/** Text that went on in another layer, as its changeset closed before it was saved or the entry moved, or an entry that opened in the only layer that has it. */
export interface Carried {
  from: CameFrom;
  fresh: boolean;
}

/** What each says once nothing waits to be saved, where it isn't the shared draft the words are in. */
const SAYS: { readonly [by in ClosedBy]?: "carried.goesOn" | "carried.awayText" | "carried.goesThere" } = { moved: "carried.goesOn", movedOut: "carried.goesOn", movedAway: "carried.awayText", only: "carried.goesThere", onlyShared: "carried.goesThere" };
/** What the text can't be saved there without: the right to write, or the lease someone else has. */
type CarriedWaits = { for: "right" } | { for: "lease"; name: string } | null;

/** What happened to the changeset the person wrote in, and where their last words are: saved, or still waiting. */
export function CarriedNotice({ from, fresh, saved, waits = null, onClose }: { from: CameFrom; fresh: boolean; saved: boolean; waits?: CarriedWaits; onClose: () => void }) {
  const { t } = useI18n();
  // An entry that opened in another layer brought no words with it.
  const settled = saved || from.by === "only" || from.by === "onlyShared";
  return (
    <div className="editor-note" role="status" data-testid="editor-carried" data-saved={settled}>
      <Icon name={settled ? "changesets" : "alert"} />
      <p className="editor-note-text">
        <strong className="editor-note-title">{t(`carried.${from.by}`, { title: from.title ?? t("working.aChangeset") })}</strong>
        <span>{waits?.for === "lease" ? t("carried.leased", { name: waits.name }) : t(waits ? "carried.notAllowed" : !settled ? "carried.unsaved" : SAYS[from.by] ?? (fresh ? "carried.newDraft" : "carried.draft"))}</span>
      </p>
      {settled ? (
        <Button size="sm" variant="quiet" onPress={onClose}>
          {t("common.close")}
        </Button>
      ) : null}
    </div>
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
 * A region of another entry was pressed on the page (a shared author, a card, the menu): whose it is, that it isn't only
 * here, and the way to edit it, saved to that entry.
 */
export function OtherEntryNote({ region, changeset, onEdit, onClose }: { region: FocusRequest; changeset: string | null; onEdit: () => void; onClose: () => void }) {
  const { t } = useI18n();
  const { api } = useApp();
  const other = useQuery({
    queryKey: ["editor-other-entry", region.entry, region.locale, changeset],
    retry: false,
    queryFn: () => api.call("entries.get", { entry: region.entry, locale: region.locale, changeset }),
  });
  const title = other.data ? (other.data.sys.title ?? t("entry.untitled")) : null;
  return (
    <div role="status">
      {other.isError ? (
        <div className="editor-note" data-testid="editor-other-closed">
          <Icon name="lock" />
          <p className="editor-note-text">{t("preview.other.closed")}</p>
          <Button size="sm" variant="quiet" onPress={onClose}>
            {t("common.close")}
          </Button>
        </div>
      ) : title === null ? null : (
        <div className="editor-note" data-testid="editor-other-entry">
          <Icon name="link" />
          <div className="editor-note-text">
            <p className="editor-note-title">{t("preview.other.title", { title })}</p>
            <p>{t("preview.other.text")}</p>
          </div>
          <div className="buttons">
            <Button size="sm" variant="primary" onPress={onEdit} data-testid="editor-edit-other">
              {t("preview.other.edit", { title })}
            </Button>
            <Button size="sm" variant="quiet" onPress={onClose}>
              {t("common.close")}
            </Button>
          </div>
        </div>
      )}
    </div>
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

