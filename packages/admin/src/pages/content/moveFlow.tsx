// Confirming a move (docs/spec/13-admin.md#content): in the shared draft, moving a published page changes the site at
// once, so the core asks for a confirmation (entries.move's dry run gives a confirm token and lists the addresses that
// change). The tree's moves (drag, Alt+arrows, cut and paste, the menu) and Move to… all go through `useMoveConfirmation`:
// a move in a changeset, or of a page the dry run says needs no confirming (an unpublished one), goes straight through;
// otherwise the person sees the addresses that change first. Where direct changes to published content need an
// approval, the refusal shows with an offer to make the move in a new changeset instead. The rules stay in the core.
import { useRef, useState, type ReactNode } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringInput, AuthoringResult } from "@aronia-cms/client/authoring";
import { useApp } from "../../app.js";
import { ProblemNotice } from "../../components/Problem.js";
import { useLayerFor } from "../../components/WorkingIn.js";
import { captureDryRun, confirmed } from "../../confirmation.js";
import { Button } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";

export type MoveInput = Omit<AuthoringInput<"entries.move">, "entry">;

type MoveResult = AuthoringResult<"entries.move">;
type Moved = NonNullable<MoveResult["moved"]>;

/** How a move ended: done, recorded in a new changeset (the shared draft needed an approval), or called off. */
export type MoveOutcome = { kind: "moved" } | { kind: "recorded"; changeset: { id: string; title: string } } | { kind: "cancelled" };

/** A move waiting for the person: the addresses it changes (to confirm), or the approval refusal (to move in a changeset). */
export interface PendingMove {
  id: string;
  title: string;
  input: MoveInput;
  state: "confirm" | "approval";
  moved: Moved | null;
  token: string | null;
  refusal: unknown;
  error: unknown;
  busy: boolean;
}

export interface MoveConfirmation {
  /** The move waiting for the person, or null. */
  pending: PendingMove | null;
  /** Moves `id` (titled `title`) as `input` says: at once where nothing needs confirming, else once the person says so. */
  run: (id: string, title: string, input: MoveInput) => Promise<MoveOutcome>;
  confirm: () => void;
  inChangeset: () => void;
  cancel: () => void;
}

export function useMoveConfirmation(): MoveConfirmation {
  const { api } = useApp();
  const { t } = useI18n();
  const [pending, setPending] = useState<PendingMove | null>(null);
  const layerFor = useLayerFor();
  const settle = useRef<((outcome: MoveOutcome) => void) | null>(null);

  const finish = (outcome: MoveOutcome) => {
    const resolve = settle.current;
    settle.current = null;
    setPending(null);
    resolve?.(outcome);
  };
  const wait = (move: PendingMove) =>
    new Promise<MoveOutcome>((resolve) => {
      // A move still waiting is called off by the next one.
      settle.current?.({ kind: "cancelled" });
      settle.current = resolve;
      setPending(move);
    });

  const run = async (id: string, title: string, asked: MoveInput): Promise<MoveOutcome> => {
    const { changeset, ...placement } = asked;
    const input: MoveInput = changeset && (await layerFor(changeset, id)) === null ? { ...placement, target: "shared" } : asked;
    if (input.changeset) {
      await api.call("entries.move", { entry: id, ...input });
      return { kind: "moved" };
    }
    let token: string | null = null;
    let dry: MoveResult;
    try {
      const captured = await captureDryRun((options) => api.call("entries.move", { entry: id, ...input }, options));
      dry = captured.result;
      token = captured.token;
    } catch (error) {
      if (isAroniaError(error) && error.reason === "approvalRequired") {
        return wait({ id, title, input, state: "approval", moved: null, token: null, refusal: error, error: null, busy: false });
      }
      throw error;
    }
    if (token === null) {
      await api.call("entries.move", { entry: id, ...input });
      return { kind: "moved" };
    }
    return wait({ id, title, input, state: "confirm", moved: dry.moved ?? null, token, refusal: null, error: null, busy: false });
  };

  const confirm = () => {
    if (pending === null || pending.token === null) return;
    const move = pending;
    setPending({ ...move, busy: true, error: null });
    api
      .call("entries.move", { entry: move.id, ...move.input }, confirmed(move.token))
      .then(() => finish({ kind: "moved" }))
      .catch((error: unknown) => setPending({ ...move, busy: false, error }));
  };

  const inChangeset = () => {
    if (pending === null) return;
    const move = pending;
    setPending({ ...move, busy: true, error: null });
    const title = t("content.move.changesetTitle", { title: move.title });
    const { target: _shared, ...placement } = move.input;
    void (async () => {
      try {
        const created = await api.call("changesets.create", { title });
        await api.call("entries.move", { entry: move.id, ...placement, changeset: created.id });
        finish({ kind: "recorded", changeset: { id: created.id, title } });
      } catch (error) {
        setPending({ ...move, busy: false, error });
      }
    })();
  };

  const cancel = () => finish({ kind: "cancelled" });

  return { pending, run, confirm, inChangeset, cancel };
}

/**
 * The question for a waiting move: the addresses it changes and Move, or the approval refusal and Move in a changeset.
 * As its own dialog it has the question as its title; inside Move to… (`inline`) that dialog's title stands.
 */
export function MoveConfirmView({ flow, inline = false }: { flow: MoveConfirmation; inline?: boolean }): ReactNode {
  const { t } = useI18n();
  const move = flow.pending;
  if (move === null) return null;
  const title = move.state === "confirm" ? t("content.move.confirmTitle", { title: move.title }) : t("reason.approvalRequired");
  const routes = move.moved?.routes ?? [];
  const more = (move.moved?.total ?? 0) - routes.length;
  return (
    <div className="move-confirm" data-testid="move-confirmation">
      {inline ? null : (
        <Heading slot="title" className="dialog-title">
          {title}
        </Heading>
      )}
      <div className="dialog-body">
        {move.state === "confirm" ? (
          <>
            <p>{routes.length > 0 ? t("content.move.confirmText") : t("content.move.noRoutes")}</p>
            {routes.length > 0 ? (
              <ul className="route-changes" data-testid="move-routes">
                {routes.map((r) => (
                  <li key={`${r.entry}|${r.locale}`} aria-label={t("content.move.routeLabel", { from: r.from, to: r.to })}>
                    <code>{r.from}</code>
                    <span aria-hidden="true"> → </span>
                    <code>{r.to}</code>
                  </li>
                ))}
              </ul>
            ) : null}
            {more > 0 ? <p className="muted">{t("content.move.moreRoutes", { count: more })}</p> : null}
          </>
        ) : (
          <>
            <ProblemNotice error={move.refusal} />
            <p>{t("content.move.approvalText")}</p>
          </>
        )}
        {move.error ? <ProblemNotice error={move.error} /> : null}
      </div>
      <div className="dialog-actions">
        <Button onPress={flow.cancel} isDisabled={move.busy}>
          {t("common.cancel")}
        </Button>
        {move.state === "confirm" ? (
          <Button variant="primary" onPress={flow.confirm} isDisabled={move.busy} data-testid="move-confirm-routes" autoFocus>
            {t("content.move.confirm")}
          </Button>
        ) : (
          <Button variant="primary" onPress={flow.inChangeset} isDisabled={move.busy} data-testid="move-in-changeset" autoFocus>
            {t("content.move.inNewChangeset")}
          </Button>
        )}
      </div>
    </div>
  );
}

/** The question as its own dialog (the tree's moves). */
export function MoveConfirmDialog({ flow }: { flow: MoveConfirmation }): ReactNode {
  return (
    <ModalOverlay className="modal-overlay" isOpen={flow.pending !== null} onOpenChange={(open) => (open ? undefined : flow.cancel())} isDismissable={!flow.pending?.busy}>
      <Modal className="modal">
        <Dialog role="alertdialog" className="dialog" data-testid="move-confirm-dialog">
          <MoveConfirmView flow={flow} />
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
