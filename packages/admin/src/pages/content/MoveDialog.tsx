// Move to… (docs/spec/13-admin.md#content): the keyboard's way to put a page anywhere in the tree. The parent is searched
// among the pages whose types the manifest's tree rules allow above this one (entries.search with a query, else the
// latest edited, in the tab's layer), or the site's top level when the page may sit there; the place among the new
// siblings is "at the end" or before or after one of them (published or not: unpublished pages hold their draft
// places). The page itself and its descendants (the first 200) aren't offered as parents. One entries.move does it,
// confirmed first when it moves a published page on the site (moveFlow); the core checks the rules and cycles again,
// and its refusal shows here.
import { useQuery } from "@tanstack/react-query";
import { useEffect, useId, useState } from "react";
import { Dialog, Heading, Label, Modal, ModalOverlay, Radio, RadioGroup } from "react-aria-components";
import { useApp } from "../../app.js";
import { Loading, ProblemNotice } from "../../components/Problem.js";
import { Button, SelectField } from "../../components/ui.js";
import { useLayerShown } from "../../components/WorkingIn.js";
import { useI18n } from "../../i18n/i18n.js";
import { parentTypesFor, typeLabel, type FormModel } from "../../model/form.js";
import { MoveConfirmView, useMoveConfirmation, type MoveOutcome } from "./moveFlow.js";
import { canPlace } from "./rules.js";
import type { TreeScope } from "./treeStore.js";

const TOP_ID = "-top";

export interface Moving {
  id: string;
  type: string;
  title: string;
}

/** Where the page went: its new parent (null: the top level), and how (moved, or recorded in a new changeset). */
export type Moved = { parent: string | null; outcome: Exclude<MoveOutcome, { kind: "cancelled" }> };

export function MoveDialog({ moving, model, scope, onClose, onMoved }: { moving: Moving | null; model: FormModel; scope: TreeScope; onClose: () => void; onMoved: (moving: Moving, moved: Moved) => void }) {
  const { t } = useI18n();
  return (
    <ModalOverlay className="modal-overlay" isOpen={moving !== null} onOpenChange={(open) => (open ? undefined : onClose())} isDismissable>
      <Modal className="modal modal-wide">
        <Dialog className="dialog" data-testid="move-dialog">
          {moving ? (
            <>
              <Heading slot="title" className="dialog-title">
                {t("content.move.title", { title: moving.title })}
              </Heading>
              <MoveBody moving={moving} model={model} scope={scope} onClose={onClose} onMoved={onMoved} />
            </>
          ) : null}
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

function useDebounced(value: string, ms: number): string {
  const [debounced, setDebounced] = useState(value);
  useEffect(() => {
    const timer = setTimeout(() => setDebounced(value), ms);
    return () => clearTimeout(timer);
  }, [value, ms]);
  return debounced;
}

function MoveBody({ moving, model, scope, onClose, onMoved }: { moving: Moving; model: FormModel; scope: TreeScope; onClose: () => void; onMoved: (moving: Moving, moved: Moved) => void }) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const type = model.types.get(moving.type);
  const parentTypes = type ? parentTypesFor(model, type) : [];
  const topAllowed = canPlace(model, moving.type, null);
  const [text, setText] = useState("");
  const q = useDebounced(text.trim(), 250);
  const searchId = useId();
  const layer = scope.changeset ? { changeset: scope.changeset } : {};
  const [parent, setParent] = useState<{ id: string; label: string } | null>(null);
  const [position, setPosition] = useState("end");
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const flow = useMoveConfirmation();
  const layerShown = useLayerShown();
  // The page's own subtree (the first 200), never offered as its new parent: the core refuses a cycle anyway.
  const subtree = useQuery({
    queryKey: ["move-subtree", scope.site, scope.changeset, moving.id],
    queryFn: async () => {
      const answer = await api.call("sites.tree", { site: scope.site, root: moving.id, limit: 200, ...layer });
      return new Set(answer.items.map((n) => n.id));
    },
  });
  const results = useQuery({
    queryKey: ["move-parents", parentTypes, scope.site, scope.changeset, q],
    enabled: parentTypes.length > 0,
    queryFn: async () => {
      const filter = { type: parentTypes, site: scope.site, ...layer, limit: 20 };
      const found = q.length > 0 ? (await api.call("entries.search", { q, ...filter })).items.map((i) => i.entry) : (await api.call("entries.find", { ...filter, sort: "-updatedAt" })).items;
      return found.filter((p) => p.id !== moving.id).map((p) => ({ id: p.id, label: `${p.title ?? t("entry.untitled")} · ${typeLabel(model, p.type)}` }));
    },
  });
  const top = { id: TOP_ID, label: t("content.move.top") };
  const below = subtree.data;
  const found = (results.data ?? []).filter((p) => p.id !== moving.id && !below?.has(p.id));
  const options = [...(topAllowed ? [top] : []), ...(parent && parent.id !== TOP_ID && !found.some((f) => f.id === parent.id) ? [parent] : []), ...found];
  // The new parent's children, to place it among them (the first 200: enough to choose a neighbour by).
  const siblings = useQuery({
    queryKey: ["move-siblings", scope.site, scope.changeset, scope.locale, parent?.id],
    enabled: parent !== null,
    queryFn: async () => {
      const answer = await api.call("sites.tree", {
        site: scope.site,
        ...(parent?.id === TOP_ID ? { depth: 0 } : { root: parent?.id ?? null, depth: 1 }),
        limit: 200,
        ...layer,
        ...(scope.locale ? { locale: scope.locale } : {}),
      });
      return answer.items.filter((n) => (parent?.id === TOP_ID ? n.depth === 0 : n.depth === 1) && n.id !== moving.id);
    },
  });
  useEffect(() => setPosition("end"), [parent?.id]);
  const positions = [
    { id: "end", label: t("content.move.atEnd") },
    ...(siblings.data ?? []).flatMap((s) => {
      const title = s.title ?? t("entry.untitled");
      return [
        { id: `before:${s.id}`, label: t("content.move.before", { title }) },
        { id: `after:${s.id}`, label: t("content.move.after", { title }) },
      ];
    }),
  ];
  const move = () => {
    if (!parent) return;
    setBusy(true);
    setError(null);
    const [where, sibling] = position.split(":");
    const input = {
      entry: moving.id,
      ...(parent.id === TOP_ID ? { root: true } : { parent: parent.id }),
      ...(where === "before" && sibling ? { before: sibling } : {}),
      ...(where === "after" && sibling ? { after: sibling } : {}),
      ...(scope.changeset ? { changeset: scope.changeset } : { target: "shared" }),
    };
    const { entry: _entry, ...placement } = input;
    flow
      .run(moving.id, moving.title, placement)
      .then((outcome) => {
        if (outcome.kind === "cancelled") {
          setBusy(false);
          return;
        }
        onClose();
        onMoved(moving, { parent: parent.id === TOP_ID ? null : parent.id, outcome });
      })
      .catch((err: unknown) => {
        setError(err);
        setBusy(false);
      });
  };
  // A published page's move asks first, in place of the form.
  if (flow.pending !== null) return <MoveConfirmView flow={flow} inline />;
  return (
    <form
      className="create-step move-step"
      onSubmit={(e) => {
        e.preventDefault();
        if (!busy && parent) move();
      }}
    >
      {parentTypes.length > 0 ? (
        <div className="field">
          <label className="field-label" htmlFor={searchId}>
            {t("content.move.search")}
          </label>
          <input id={searchId} className="input" type="search" value={text} placeholder={i18n.list(parentTypes.map((p) => typeLabel(model, p)))} onChange={(e) => setText(e.target.value)} />
        </div>
      ) : null}
      <div aria-live="polite" aria-busy={results.isFetching}>
        {results.isPending && parentTypes.length > 0 ? <Loading label={t("common.loading")} /> : null}
        {results.isError ? <ProblemNotice error={results.error} /> : null}
        {options.length === 0 && !results.isPending ? <p className="muted">{t("content.move.nowhere")}</p> : null}
        {options.length > 0 ? (
          <RadioGroup
            className="radio-group parent-options"
            value={parent?.id ?? null}
            onChange={(id) => {
              const choice = options.find((o) => o.id === id);
              if (choice) setParent(choice);
            }}
          >
            <Label className="field-label">{t("content.move.parent")}</Label>
            {options.map((o) => (
              <Radio key={o.id} value={o.id} className="radio-card radio-compact">
                <span className="radio-dot" aria-hidden="true" />
                <span className="radio-text">
                  <span className="radio-label">{o.label}</span>
                </span>
              </Radio>
            ))}
          </RadioGroup>
        ) : null}
      </div>
      {parent ? (
        siblings.isPending ? (
          <Loading label={t("common.loading")} />
        ) : (
          <SelectField label={t("content.move.position")} value={position} onChange={setPosition} options={positions} />
        )
      ) : null}
      <p className="muted">{layerShown(scope.changeset, moving.id) ? t("content.action.inChangeset") : t("content.move.inShared")}</p>
      {error ? <ProblemNotice error={error} changeset={scope.changeset} /> : null}
      <div className="dialog-actions">
        <Button onPress={onClose}>{t("common.cancel")}</Button>
        <Button type="submit" variant="primary" isDisabled={busy || parent === null} data-testid="move-confirm">
          {t("content.move.confirm")}
        </Button>
      </div>
    </form>
  );
}
