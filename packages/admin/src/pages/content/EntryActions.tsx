// The Content section's entry actions (docs/spec/13-admin.md#content): unpublish, delete, restore and duplicate, each
// in the tab's layer (the shared draft, or recorded in the working changeset). A dry run first says what the call would
// do (its changes, side effects and warnings, as the core reports them); the real call carries the confirm token when
// the dry run gave one. Before an unpublish or a delete it says where the entry is used (UsedBy.tsx). Nothing here decides whether the action is allowed: the core's refusal shows as it comes.
import { useQueryClient } from "@tanstack/react-query";
import { describeAdding } from "../../api.js";
import { useEffect, useState } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import { isAroniaError } from "@aronia-cms/client";
import type { AuthoringCallOptions, AuthoringResult } from "@aronia-cms/client/authoring";
import { useApp } from "../../app.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { useLayerFor, useNewLayer, type NewLayer } from "../../components/WorkingIn.js";
import { changesetTitle } from "../../model/review.js";
import { captureDryRun, confirmed } from "../../confirmation.js";
import { Button, Notice } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { RecentUse } from "../statistics/WorthALook.js";
import { FormDeleteNote } from "../forms/FormDeleteNote.js";
import type { PlainKey } from "../../i18n/types.js";
import { UsedBy, useUses } from "./UsedBy.js";

export type EntryAction = "unpublish" | "delete" | "restore" | "duplicate";

type Result = AuthoringResult<"entries.delete">;

const TITLES: { readonly [A in EntryAction]: PlainKey } = {
  unpublish: "content.action.unpublish.title",
  delete: "content.action.delete.title",
  restore: "content.action.restore.title",
  duplicate: "content.action.duplicate.title",
};

/** The titles for a page (a tree page, or any entry of a page type): "Delete this page?". */
const PAGE_TITLES: { readonly [A in EntryAction]: PlainKey } = {
  unpublish: "content.action.unpublish.titlePage",
  delete: "content.action.delete.titlePage",
  restore: "content.action.restore.titlePage",
  duplicate: "content.action.duplicate.titlePage",
};

const CONFIRMS: { readonly [A in EntryAction]: PlainKey } = {
  unpublish: "content.action.unpublish",
  delete: "content.action.delete",
  restore: "content.action.restore",
  duplicate: "content.action.duplicate",
};

const TEXTS: { readonly [A in EntryAction]: PlainKey } = {
  unpublish: "content.action.unpublish.text",
  delete: "content.action.delete.text",
  restore: "content.action.restore.text",
  duplicate: "content.action.duplicate.text",
};

/** What an action changes beyond the entry itself (its side effects), counted per path's first segment. */
function effectsOf(result: Result): string[] {
  return (result.sideEffects ?? []).map((e) => e.path);
}

const isReferenced = (error: unknown) => isAroniaError(error) && error.reason === "referenced";

export function EntryActionDialog({
  action,
  entry,
  title,
  changeset,
  page = false,
  shared = false,
  type = null,
  onClose,
  onDone,
}: {
  /** The action asked for; null keeps the dialog closed. */
  action: EntryAction | null;
  entry: string;
  title: string;
  /** The changeset the tab works in. One that was sent takes only what changes it already. */
  changeset: string | null;
  /** Whether the entry is a page (the title says "this page" rather than "this entry"). */
  page?: boolean;
  /** It belongs to no site. */
  shared?: boolean;
  /** The entry's type key: a form's deletion also says how many submissions it has and that they stay readable. */
  type?: string | null;
  onClose: () => void;
  /** After the real call: the result (a duplicate's new entry is `result.entry`), and the changeset it went into. */
  onDone: (action: EntryAction, result: Result, changeset: string | null) => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const layerFor = useLayerFor();
  const newLayer = useNewLayer();
  const [dry, setDry] = useState<{ result: Result; token: string | null; into: NewLayer } | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const client = useQueryClient();
  // The one that takes the entry off the site, when it is one.
  const takes = action === "unpublish" || action === "delete" ? action : null;
  // Where the act goes, once that is known: the uses are read there. A request that was sent takes only what changes it already.
  const [into, setInto] = useState<{ changeset: string | null } | null>(null);
  const uses = useUses(entry, into?.changeset ?? null, takes !== null && into !== null);
  const layerOf = async (act: EntryAction): Promise<NewLayer> => (act === "duplicate" ? newLayer(changeset, entry) : { changeset: await layerFor(changeset, entry), joins: null });
  const run = (act: EntryAction, { changeset: into }: NewLayer, options: AuthoringCallOptions): Promise<Result> => {
    const input = { entry, ...(into ? { changeset: into } : { target: "shared" }) };
    switch (act) {
      case "unpublish":
        return api.call("entries.unpublish", input, options);
      case "delete":
        return api.call("entries.delete", input, options);
      case "restore":
        return api.call("entries.restore", input, options);
      case "duplicate":
        return api.call("entries.duplicate", input, options);
    }
  };
  const tryOut = async (act: EntryAction, into: NewLayer) => ({ ...(await captureDryRun((options) => run(act, into, options))), into });
  useEffect(() => {
    if (action === null) return;
    let live = true;
    setDry(null);
    setInto(null);
    setError(null);
    setBusy(false);
    layerOf(action)
      .then((to) => {
        if (live) setInto(to);
        return tryOut(action, to);
      })
      .then((tried) => {
        if (live) setDry(tried);
      })
      .catch((err: unknown) => {
        if (live) setError(err);
      });
    return () => {
      live = false;
    };
    // Asked again each time the dialog opens for an action.
  }, [action, entry, changeset]);
  const confirm = () => {
    if (action === null || dry === null) return;
    setBusy(true);
    setError(null);
    layerOf(action)
      .then(async (into) => {
        // The changeset was sent since the dialog said where this goes: it says so again first.
        if (into.changeset !== dry.into.changeset || (into.joins === null) !== (dry.into.joins === null)) {
          setInto(into);
          setDry(await tryOut(action, into));
          setBusy(false);
          return;
        }
        const result = await run(action, into, confirmed(dry.token));
        // What the fields that point at it have read of it, its file and its name, says it is still there.
        for (const queryKey of [["asset-file", entry], ["entry-title", entry], ["entry-gone", entry]]) void client.invalidateQueries({ queryKey });
        onClose();
        onDone(action, result, into.changeset);
      })
      .catch(async (err: unknown) => {
        // What must have it may have come since the dialog opened.
        if (takes !== null && isReferenced(err)) await uses.refetch();
        setError(err);
        setBusy(false);
      });
  };
  // Published content must have it: said with the uses, in the page's words, once they are read.
  const referenced = takes !== null && isReferenced(error);
  const explained = referenced && !uses.isError && uses.data !== undefined && (uses.data.complete || uses.data.users.some((u) => u.required));
  const effects = dry ? effectsOf(dry.result) : [];
  const warnings = dry?.result.warnings ?? [];
  // A delete that hides pages under it (never published, or taken down) says so in the UI language, with the count.
  const hidden = warnings.find((w) => w.code === "unplacedChildren") ?? null;
  const others = warnings.filter((w) => w !== hidden);
  return (
    <ModalOverlay className="modal-overlay" isOpen={action !== null} onOpenChange={(open) => (open ? undefined : onClose())} isDismissable>
      <Modal className="modal">
        <Dialog role="alertdialog" className="dialog" data-testid="entry-action-dialog">
          {action === null ? null : (
            <>
              <Heading slot="title" className="dialog-title">
                {t((page ? PAGE_TITLES : TITLES)[action])}
              </Heading>
              <div className="dialog-body">
                <p>
                  <strong>{title}</strong>
                </p>
                <p>{t(TEXTS[action])}</p>
                {action === "delete" && type === "form" ? <FormDeleteNote entry={entry} /> : null}
                {dry?.into.joins ? (
                  <Notice tone="warning" testId="joins-sent">
                    <p>{t("content.action.joinsSent", { changeset: changesetTitle(dry.into.joins, i18n) })}</p>
                  </Notice>
                ) : (
                  <p className="muted">{(dry ? dry.into.changeset : changeset) ? t("content.action.inChangeset") : t("content.action.inShared")}</p>
                )}
                {takes ? <UsedBy uses={uses} act={takes} request={(into ? into.changeset : changeset) !== null} changeset={into ? into.changeset : changeset} refused={referenced} failed={error !== null} onLeave={onClose} /> : null}
                {takes ? <RecentUse entry={entry} shared={shared} /> : null}
                {dry === null && !error ? <Loading label={t("content.action.checking")} /> : null}
                {effects.length > 0 ? (
                  <p data-testid="entry-action-effects">{t("content.action.effects", { count: effects.length })}</p>
                ) : null}
                {hidden ? (
                  <Notice tone="warning" testId="unplaced-children" title={t("content.action.unplacedChildren.title", { count: hidden.count ?? 0 })}>
                    <p>{t("content.action.unplacedChildren.text", { count: hidden.count ?? 0 })}</p>
                  </Notice>
                ) : null}
                {others.length > 0 ? (
                  <ul className="entry-action-warnings" data-testid="entry-action-warnings">
                    {others.map((w, i) => (
                      <li key={i}>{w.message}</li>
                    ))}
                  </ul>
                ) : null}
                {error && !explained ? <ProblemNotice {...(action === "duplicate" ? { problem: describeAdding(error, i18n) } : { error })} /> : null}
              </div>
              <div className="dialog-actions">
                <Button onPress={onClose}>{t("common.cancel")}</Button>
                <Button variant={action === "delete" || action === "unpublish" ? "danger" : "primary"} isDisabled={busy || dry === null || uses.isFetching} onPress={confirm} data-testid="entry-action-confirm">
                  {t(CONFIRMS[action])}
                </Button>
              </div>
            </>
          )}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
