// Who may read an entry (docs/spec/13-admin.md#visibility-m20, M20-D), in the editor's Details tab beside where the page
// sits: its own visibility, what it inherits from the pages above it and from where, its type's minimum, and who reads it
// on the site in the end. Changing it is entries.setVisibility: the dry run first, then narrowing applies; widening asks,
// naming how many pages become readable by whom, and confirms with the dry run's token. Without content.visibility it is
// read-only (a hint from access.mine; the core decides). In a changeset a change is recorded there and shows as one.
import { useEffect, useState } from "react";
import { Dialog, Heading, Label, Modal, ModalOverlay, Radio, RadioGroup, Text } from "react-aria-components";
import { useQuery } from "@tanstack/react-query";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { useAccess, useApp, type Access } from "../app.js";
import { useLayerFor } from "../components/WorkingIn.js";
import { confirmed, dryRun } from "../confirmation.js";
import { Icon } from "../components/icons.js";
import { ProblemNotice } from "../components/Problem.js";
import { Badge, Button, CheckboxField, Notice } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import type { FormModel, TypeDef } from "../model/form.js";
import { sameId } from "../model/review.js";
import {
  choiceOf,
  isPublic,
  namesLabel,
  namesOf,
  requirementsLabel,
  requirementsOf,
  sameNames,
  whoLabel,
  type Requirements,
  type VisibilityChoice,
} from "../model/visibility.js";
import type { EditorTarget } from "./session.js";

type Entry = AuthoringResult<"entries.get">;
type SetResult = AuthoringResult<"entries.setVisibility">;

/** An ancestor as the panel names it: its own visibility, where it is, and its type (for the type's minimum). */
export interface Ancestor {
  id: string;
  type: string;
  title: string | null;
  url: string | null;
  visibility: readonly string[];
}

/** The most pages above an entry the panel reads (the tree is at most 64 deep). */
const MAX_DEPTH = 64;

/**
 * Whether the actor may change visibility on an entry of this type on this site: content.visibility there (a hint). For
 * an actor with a limited grant the core's answer for the entry where the layer has it (`sys.rights`, M21-B) decides.
 */
export function mayChangeVisibility(access: Access | undefined, site: string | null, type: string, rights?: { invariant: readonly string[] } | null): boolean {
  if (rights) return rights.invariant.includes("content.visibility");
  if (access === undefined) return true;
  const scoped = site !== null ? access.sites.find((s) => s.site === site)?.types.find((t) => t.type === type) : access.unsited?.find((t) => t.type === type);
  const permissions = scoped?.permissions ?? access.permissions;
  return permissions.includes("content.visibility") || permissions.includes("*");
}

/** What an entry inherits from the pages above it: each requirement an ancestor (or its type) sets, with where it comes from. */
export function inherited(ancestors: readonly Ancestor[], model: FormModel): { requirement: readonly string[]; from: Ancestor }[] {
  const out: { requirement: readonly string[]; from: Ancestor }[] = [];
  // Nearest first: a page's own requirement is named once, at the page nearest the entry that sets it.
  for (const a of ancestors) {
    const own = isPublic(a.visibility) ? [] : [a.visibility];
    const min = model.types.get(a.type)?.visibility;
    for (const requirement of [...own, ...(min ? [min] : [])]) {
      if (!out.some((o) => sameNames(o.requirement, requirement))) out.push({ requirement, from: a });
    }
  }
  return out;
}

/** The pages above an entry in the editor's layer, nearest first (read one at a time; the tree is shallow). */
function useAncestors(parent: string | null, changeset: string | null) {
  const { api } = useApp();
  return useQuery({
    queryKey: ["visibility-ancestors", parent, changeset],
    enabled: parent !== null,
    queryFn: async () => {
      const out: Ancestor[] = [];
      for (let at: string | null = parent; at !== null && out.length < MAX_DEPTH; ) {
        const read: Entry = await api.call("entries.get", { entry: at, ...(changeset ? { changeset } : {}) });
        out.push({ id: read.id, type: read.type, title: read.sys.title, url: read.sys.address ?? null, visibility: read.sys.visibility ?? ["public"] });
        at = read.sys.parent;
      }
      return out;
    },
  });
}

export function VisibilityPanel({
  sys,
  target,
  model,
  type,
  onChanged,
}: {
  sys: Entry["sys"];
  target: EditorTarget;
  model: FormModel;
  type: TypeDef;
  onChanged: (message: string) => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const access = useAccess();
  const [open, setOpen] = useState(false);
  const own = sys.visibility ?? ["public"];
  const ancestors = useAncestors(type.tree ? sys.parent : null, target.changeset);
  const from = inherited(ancestors.data ?? [], model);
  const minimum = type.visibility ?? null;
  const readers: Requirements = [...requirementsOf(own), ...(minimum ? [minimum] : []), ...from.map((f) => f.requirement)];
  const canChange = mayChangeVisibility(access.data, sys.site, type.key, sys.rights);
  const changedHere = target.changeset !== null && sys.visibilityChanged === true;
  const live = sys.status !== "unpublished";
  return (
    <section className="panel editor-visibility" aria-labelledby="editor-visibility-title" data-testid="visibility-panel">
      <header className="panel-header">
        <h2 id="editor-visibility-title" className="panel-title">
          <Icon name="lock" />
          {t("visibility.title")}
        </h2>
        {changedHere ? (
          <span className="chip chip-changeset" data-testid="visibility-changed">
            {t("visibility.changedHere")}
          </span>
        ) : null}
      </header>
      <div className="panel-body">
        <dl className="facts">
          <div>
            <dt>{t("visibility.own")}</dt>
            <dd data-testid="visibility-own">{namesLabel(own, model, i18n)}</dd>
          </div>
          {type.tree ? (
            <div>
              <dt>{t("visibility.inherits")}</dt>
              <dd data-testid="visibility-inherits">
                {from.length === 0 ? (
                  t("visibility.inheritsNothing")
                ) : (
                  <ul className="visibility-from">
                    {from.map((f) => (
                      <li key={`${f.from.id}:${f.requirement.join("|")}`}>
                        {t("visibility.inheritsFrom", { who: namesLabel(f.requirement, model, i18n), page: f.from.url ?? f.from.title ?? t("entry.untitled") })}
                      </li>
                    ))}
                  </ul>
                )}
              </dd>
            </div>
          ) : null}
          {minimum ? (
            <div>
              <dt>{t("visibility.typeMinimum")}</dt>
              <dd data-testid="visibility-minimum">{namesLabel(minimum, model, i18n)}</dd>
            </div>
          ) : null}
          <div>
            <dt>{t("visibility.readers")}</dt>
            <dd className="visibility-readers" data-testid="visibility-readers">
              {readers.length > 0 ? <Icon name="lock" /> : null}
              {requirementsLabel(readers, model, i18n)}
            </dd>
          </div>
        </dl>
        {canChange ? (
          <>
            <p className="muted visibility-when">{target.changeset ? null : live ? t("visibility.liveShared") : t("visibility.notLive")}</p>
            <Button onPress={() => setOpen(true)} data-testid="visibility-change">
              {t("visibility.change")}
            </Button>
          </>
        ) : (
          <p className="muted" data-testid="visibility-readonly">
            {t("visibility.readOnly")}
          </p>
        )}
      </div>
      {open ? (
        <VisibilityDialog
          isOpen={open}
          onOpenChange={setOpen}
          current={own}
          model={model}
          target={target}
          live={live}
          onDone={(result) => {
            setOpen(false);
            onChanged(t("visibility.saved", { who: namesLabel(result.visibility?.after ?? own, model, i18n) }));
          }}
        />
      ) : null}
    </section>
  );
}

/**
 * The choice of who may read an entry, then what it changes: the dry run of entries.setVisibility. Narrowing (or
 * nothing widening) applies at once; widening shows how many pages become readable by whom and confirms with the dry
 * run's token.
 */
export function VisibilityDialog({
  isOpen,
  onOpenChange,
  current,
  model,
  target,
  live,
  onDone,
}: {
  isOpen: boolean;
  onOpenChange: (open: boolean) => void;
  current: readonly string[];
  model: FormModel;
  target: EditorTarget;
  live: boolean;
  onDone: (result: SetResult) => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const groups = model.groups ?? [];
  const [choice, setChoice] = useState<VisibilityChoice>(() => choiceOf(current));
  const [picked, setPicked] = useState<readonly string[]>(() => (choice.kind === "groups" ? choice.groups : []));
  const [widening, setWidening] = useState<{ result: SetResult; token: string } | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const chosen: VisibilityChoice = choice.kind === "groups" ? { kind: "groups", groups: picked } : choice;
  const empty = chosen.kind === "groups" && chosen.groups.length === 0;
  // Where the change goes, as the dialog says it. The form may go on elsewhere with the dialog open, and the changeset may be
  // sent: nothing is applied there before the person has read that and says so again.
  const [layer, setLayer] = useState(target.changeset);
  const [moved, setMoved] = useState(false);
  const goesTo = (next: string | null): boolean => {
    if (sameId(next, layer)) return false;
    setLayer(next);
    setMoved(true);
    setWidening(null);
    return true;
  };
  useEffect(() => void goesTo(target.changeset), [target.changeset]);
  const layerFor = useLayerFor();
  /** What is sent, or null where it would go somewhere else than the dialog says. */
  const inputNow = async () => {
    const changeset = await layerFor(target.changeset, target.entry);
    if (goesTo(changeset)) return null;
    return { entry: target.entry, visibility: namesOf(chosen), ...(changeset ? { changeset } : { target: "shared" }) };
  };
  const save = () => {
    setBusy(true);
    setError(null);
    inputNow()
      .then(async (input) => {
        if (input === null) return;
        const { result: dry, token } = await dryRun(api, "entries.setVisibility", input);
        if (dry.visibility?.widens && token) {
          setWidening({ result: dry, token });
          return;
        }
        onDone(await api.call("entries.setVisibility", input, confirmed(token)));
      })
      .catch((err: unknown) => setError(err))
      .finally(() => setBusy(false));
  };
  const confirm = () => {
    if (!widening) return;
    setBusy(true);
    setError(null);
    inputNow()
      .then(async (input) => {
        if (input !== null) onDone(await api.call("entries.setVisibility", input, confirmed(widening.token)));
      })
      .catch((err: unknown) => setError(err))
      .finally(() => setBusy(false));
  };
  const count = widening?.result.visibility?.count ?? 0;
  // Who reads the entry afterwards (with what it inherits), as the dry run computed it.
  const after = widening?.result.visibility?.pages.find((p) => p.entry === target.entry)?.after ?? requirementsOf(widening?.result.visibility?.after);
  const who = whoLabel(after, model, i18n);
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={onOpenChange} isDismissable>
      <Modal className="modal">
        <Dialog role={widening ? "alertdialog" : "dialog"} className="dialog" data-testid="visibility-dialog">
          {({ close }) =>
            widening ? (
              <>
                <Heading slot="title" className="dialog-title">
                  {t("visibility.widen.title")}
                </Heading>
                <div className="dialog-body">
                  <Notice tone="warning">
                    <p data-testid="visibility-widen">{t("visibility.widen.text", { count, who })}</p>
                  </Notice>
                  <p>{layer ? t("visibility.widen.later") : live ? t("visibility.widen.live") : t("visibility.notLive")}</p>
                  {error ? <ProblemNotice error={error} /> : null}
                </div>
                <div className="dialog-actions">
                  <Button onPress={close}>{t("common.cancel")}</Button>
                  <Button variant="primary" isDisabled={busy} onPress={confirm} data-testid="visibility-confirm">
                    {t("visibility.widen.confirm")}
                  </Button>
                </div>
              </>
            ) : (
              <form
                onSubmit={(e) => {
                  e.preventDefault();
                  if (!empty && !busy) save();
                }}
              >
                <Heading slot="title" className="dialog-title">
                  {t("visibility.dialog.title")}
                </Heading>
                <div className="dialog-body">
                  {moved ? (
                    <Notice tone="warning" role="alert" testId="visibility-moved" title={t("visibility.moved")}>
                      <p>{layer ? t("visibility.widen.later") : live ? t("visibility.liveShared") : t("visibility.notLive")}</p>
                    </Notice>
                  ) : null}
                  <p className="muted">{t("visibility.dialog.help")}</p>
                  <RadioGroup
                    className="radio-group"
                    aria-label={t("visibility.dialog.title")}
                    value={chosen.kind}
                    onChange={(v) => setChoice(v === "signedIn" ? { kind: "signedIn" } : v === "groups" ? { kind: "groups", groups: picked } : { kind: "public" })}
                  >
                    <Radio value="public" className="radio-card">
                      <span className="radio-dot" aria-hidden="true" />
                      <span className="radio-text">
                        <span className="radio-label">{t("visibility.everyone")}</span>
                      </span>
                    </Radio>
                    <Radio value="signedIn" className="radio-card">
                      <span className="radio-dot" aria-hidden="true" />
                      <span className="radio-text">
                        <span className="radio-label">{t("visibility.signedIn")}</span>
                      </span>
                    </Radio>
                    <Radio value="groups" className="radio-card" isDisabled={groups.length === 0}>
                      <span className="radio-dot" aria-hidden="true" />
                      <span className="radio-text">
                        <span className="radio-label">{t("visibility.dialog.someGroups")}</span>
                        {groups.length === 0 ? (
                          <Text slot="description" className="radio-description">
                            {t("visibility.dialog.noModelGroups")}
                          </Text>
                        ) : null}
                      </span>
                    </Radio>
                  </RadioGroup>
                  {chosen.kind === "groups" ? (
                    <fieldset className="visibility-groups">
                      <legend className="field-label">{t("visibility.dialog.groups")}</legend>
                      {groups.map((g) => (
                        <CheckboxField
                          key={g.key}
                          isSelected={picked.includes(g.key)}
                          onChange={(on) => setPicked(on ? [...picked, g.key] : picked.filter((k) => k !== g.key))}
                        >
                          {g.label}
                          {g.description ? <span className="muted"> · {g.description}</span> : null}
                        </CheckboxField>
                      ))}
                      {empty ? (
                        <p className="field-hint" role="status">
                          {t("visibility.dialog.noGroups")}
                        </p>
                      ) : null}
                    </fieldset>
                  ) : null}
                  {error ? <ProblemNotice error={error} /> : null}
                </div>
                <div className="dialog-actions">
                  <Button onPress={close}>{t("common.cancel")}</Button>
                  <Button variant="primary" type="submit" isDisabled={busy || empty || sameNames(namesOf(chosen), current)} data-testid="visibility-save">
                    {busy ? t("visibility.dialog.saving") : t("visibility.dialog.save")}
                  </Button>
                </div>
              </form>
            )
          }
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}

/** A small mark naming who reads something narrower than everyone: the tree, the media library. */
export function RestrictedMark({ requirements, model, testId }: { requirements: Requirements; model: FormModel | undefined; testId?: string }) {
  const i18n = useI18n();
  const label = i18n.t("visibility.restricted", { who: whoLabel(requirements, model, i18n) });
  return (
    <span className="restricted-mark" title={label} data-testid={testId}>
      <Icon name="lock" />
      <span className="visually-hidden">{label}</span>
    </span>
  );
}

/** A badge-like mark for a restricted asset or page in a list (its visibility in words). */
export function RestrictedBadge({ requirements, model }: { requirements: Requirements; model: FormModel | undefined }) {
  const i18n = useI18n();
  return (
    <Badge className="badge-restricted" testId="restricted-badge">
      <Icon name="lock" />
      {requirementsLabel(requirements, model, i18n)}
    </Badge>
  );
}
