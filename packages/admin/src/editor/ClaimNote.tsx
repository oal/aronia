// Someone else has a field of the open form (docs/spec/13-admin.md#field-claims): the note on it, which says who, where the
// person's own last words there are, and how to go on. The other fields stay as they are.
import { useAdminClient, throughAgent } from "../app.js";
import { Icon } from "../components/icons.js";
import { Button } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { useForm } from "./context.js";
import { holderName } from "./lease.js";
import { useCopyUnsaved, type OpenForm } from "./leave.js";

const NONE: readonly OpenForm[] = [];

/** `field`: a top field of the form. Nothing while nobody else has it. */
export function ClaimNote({ field, id }: { field: string; id?: string }) {
  const { t } = useI18n();
  const adminClient = useAdminClient();
  const ctx = useForm();
  const { session, model } = ctx;
  const claim = ctx.claims.get(field);
  const type = model.types.get(ctx.entryType);
  const waits = claim !== undefined && claim.status !== "arriving" && session.unsavedAt(field);
  const { copy, feedback, warning } = useCopyUnsaved(waits && type ? [{ session, model, type }] : NONE, field);
  if (claim === undefined) return null;
  const { status, holder } = claim;
  const name = holderName(holder, t, adminClient);
  const agent = throughAgent(holder.actor, adminClient);
  const title = t(status === "arriving" ? "lease.arriving.title" : status === "taken" ? "claim.taken" : status === "free" ? "lease.free.title" : "claim.title", { name });
  const text = status === "arriving" ? t("lease.arriving.text") : waits ? t(session.isInHistory(field) ? "lease.words.kept" : "lease.words.waiting") : t("claim.text");
  return (
    <div className="editor-note claim-note" id={id} data-testid="claim-note" data-status={status}>
      <Icon name={agent ? "spark" : "pencil"} {...(agent ? { className: "agent-spark" } : {})} />
      <div className="editor-note-text">
        <p className="editor-note-title" role="status">
          {title}
        </p>
        <p>{text}</p>
        {waits ? (
          <>
            {warning}
            {feedback}
          </>
        ) : null}
      </div>
      {status === "arriving" ? null : (
        <div className="buttons">
          <Button size="sm" onPress={() => ctx.takeOverField(field)}>
            {t(status === "other" && !waits ? "lease.takeOver" : "lease.takeBack")}
          </Button>
          {waits ? (
            <>
              <Button size="sm" onPress={() => void copy()}>
                {t("editor.leave.copy")}
              </Button>
              <Button
                size="sm"
                variant="quiet"
                onPress={() => {
                  session.leaveField();
                  // What was typed last is held with the rest first.
                  void session.flush().then(() => {
                    session.discardHeld(field);
                    void session.reread();
                  });
                }}
              >
                {t("refused.discard")}
              </Button>
            </>
          ) : null}
        </div>
      )}
    </div>
  );
}

/** Others have fields of the form that something needs all of: who, and taking over from them, which does it. */
export function WholeHeld({ text, onTakeOver }: { text: string; onTakeOver: () => void }) {
  const { t } = useI18n();
  return (
    <div className="editor-note claim-note" data-testid="whole-held">
      <Icon name="pencil" />
      <p className="editor-note-text" role="status">
        {text}
      </p>
      <div className="buttons">
        <Button size="sm" onPress={onTakeOver}>
          {t("lease.takeOver")}
        </Button>
      </div>
    </div>
  );
}
