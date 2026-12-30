// Taking back what the person asked approval of (docs/spec/13-admin.md#where-edits-go): the entry's edits go from the changeset
// to the shared draft (changesets.removeEntry with move), with the pictures and files that went along, and any other entry
// the person ticks. The rest stays in the request. A changeset left empty is abandoned. Each move's dry run comes first and says what
// won't be as it was, or who else could read it. Holds no rule: every step is the core's to refuse, and trying again goes
// on from what the changeset still has.
import { useQuery } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import { Dialog, Heading, Modal, ModalOverlay } from "react-aria-components";
import type { AuthoringOperations } from "@aronia-cms/client/authoring";
import { mayRun, useAccess, useApp, type ChangesetRecord } from "../app.js";
import { builtInLabel } from "../components/fieldLabels.js";
import { Loading, ProblemNotice } from "../components/Problem.js";
import { Button, CheckboxField, Notice } from "../components/ui.js";
import { captureDryRun, confirmed } from "../confirmation.js";
import { useI18n } from "../i18n/i18n.js";
import type { FormModel } from "../model/form.js";
import { labelOf, type Held } from "../pages/changeset/ChangesetEntries.js";
import { NotAsItIsNotice, notAsItIs, sameReaders, widerReaders, WiderReadersText } from "../pages/changeset/EditsGo.js";

type Removal = AuthoringOperations["changesets.removeEntry"]["input"];

const moveOf = (changeset: string, held: Held): Removal => {
  const read = held.parts.map((p) => p.revision);
  return { changeset, entry: held.id, move: true, ...(read.length > 0 ? { baseRevision: Math.max(...read) } : {}) };
};

export function TakeBackDialog({ changeset, entry, title, model, isOpen, onClose, saved, onTaken }: {
  changeset: string;
  entry: string;
  title: string;
  model: FormModel;
  isOpen: boolean;
  onClose: () => void;
  /** Writes what the open form holds, and whether all of it is saved. */
  saved: () => Promise<boolean>;
  /** The entry is back in the shared draft. */
  onTaken: () => Promise<void>;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const access = useAccess().data;
  const [picked, setPicked] = useState<ReadonlySet<string> | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [unsaved, setUnsaved] = useState(false);
  const [busy, setBusy] = useState(false);
  const read = async (): Promise<ChangesetRecord> => api.call("changesets.get", { changeset });
  const view = useQuery({ queryKey: ["take-back", changeset], queryFn: read, enabled: isOpen, gcTime: 0, staleTime: Number.POSITIVE_INFINITY, retry: false });
  useEffect(() => {
    if (!isOpen) return;
    setPicked(null);
    setError(null);
    setUnsaved(false);
  }, [isOpen]);
  const others = (view.data?.entries ?? []).filter((e) => e.id !== entry);
  const ticked = picked ?? new Set(others.filter((e) => (model.types.get(e.type)?.assetKind ?? null) !== null).map((e) => e.id));
  // The entry first, and what it uses after it.
  const going = (record: ChangesetRecord) => [...record.entries.filter((e) => e.id === entry), ...record.entries.filter((e) => e.id !== entry && ticked.has(e.id))];
  const checks = useQuery({
    queryKey: ["take-back", changeset, "check", view.dataUpdatedAt, [...ticked].sort().join()],
    enabled: isOpen && view.data !== undefined,
    gcTime: 0,
    staleTime: Number.POSITIVE_INFINITY,
    retry: false,
    queryFn: async () => {
      const found: { held: Held; warnings: Awaited<ReturnType<typeof move>>["warnings"] }[] = [];
      for (const held of going(view.data!)) found.push({ held, warnings: (await move(held, true)).warnings });
      return found;
    },
  });
  /** One entry's move, or its dry run alone. */
  async function move(held: Held, dry = false) {
    const input = moveOf(changeset, held);
    const { result, token } = await captureDryRun((options) => api.call("changesets.removeEntry", input, options));
    if (dry) return result;
    const readers = widerReaders(result.warnings);
    const shown = widerReaders(checks.data?.find((c) => c.held.id === held.id)?.warnings);
    // More people could read it than the person was shown: that is shown first.
    if (readers !== null && !sameReaders(readers, shown)) throw new Error(t("takeBack.changed"));
    return api.call("changesets.removeEntry", input, confirmed(token));
  }
  const take = async () => {
    if (busy) return;
    setBusy(true);
    setError(null);
    setUnsaved(false);
    try {
      if (!(await saved())) return setUnsaved(true);
      for (const held of going(await read())) await move(held);
      const left = await read();
      if (left.entries.length === 0 && mayRun(access, "changesets.abandon")) {
        try {
          const send = (options: Parameters<typeof api.call>[2]) => api.call("changesets.abandon", { changeset, version: left.version }, options);
          await send(confirmed((await captureDryRun(send)).token));
        } catch {
          // Empty, it stays among the changesets, where it can be abandoned.
        }
      }
      onClose();
      await onTaken();
    } catch (err) {
      setError(err);
      await view.refetch();
    } finally {
      setBusy(false);
    }
  };
  const problem = error ?? view.error ?? checks.error;
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={(open) => (open ? undefined : onClose())} isDismissable={!busy} isKeyboardDismissDisabled={busy}>
      <Modal className="modal">
        <Dialog className="dialog" data-testid="take-back">
          <Heading slot="title" className="dialog-title">
            {t("takeBack.title", { title })}
          </Heading>
          <div className="dialog-body">
            <p>{t("takeBack.text")}</p>
            {others.length > 0 ? (
              <fieldset className="take-back-others" data-testid="take-back-others">
                <legend>{t("takeBack.others")}</legend>
                {others.map((e) => (
                  <CheckboxField
                    key={e.id}
                    isSelected={ticked.has(e.id)}
                    isDisabled={busy}
                    onChange={(on) => setPicked(new Set(on ? [...ticked, e.id] : [...ticked].filter((id) => id !== e.id)))}
                  >
                    {e.title ?? t("entry.untitled")}
                  </CheckboxField>
                ))}
              </fieldset>
            ) : null}
            {(checks.data ?? []).map(({ held, warnings }) => {
              const said = notAsItIs(warnings);
              const wider = widerReaders(warnings);
              return (
                <div key={held.id}>
                  <NotAsItIsNotice leftOut={said.leftOut} fields={said.fields.map((key) => labelOf(model, held.type, key, builtInLabel(t)))} />
                  {wider !== null ? (
                    <Notice tone="warning" testId="take-back-widens">
                      <WiderReadersText readers={wider} model={model} />
                    </Notice>
                  ) : null}
                </div>
              );
            })}
            {unsaved ? (
              <Notice tone="warning" role="alert" testId="take-back-unsaved">
                <p>{t("publish.unsaved")}</p>
              </Notice>
            ) : null}
            {problem ? <ProblemNotice error={problem} /> : view.isPending || checks.isPending ? <Loading label={t("content.action.checking")} /> : null}
          </div>
          <div className="dialog-actions">
            <Button onPress={onClose} isDisabled={busy}>
              {t("common.cancel")}
            </Button>
            <Button variant="primary" onPress={() => void take()} isDisabled={busy || checks.data === undefined || checks.error !== null} data-testid="take-back-confirm">
              {t(busy ? "takeBack.taking" : "takeBack.confirm")}
            </Button>
          </div>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
