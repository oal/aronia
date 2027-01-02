// New (docs/spec/13-admin.md#content): the button in the panel's Site tab, on the welcome page and in Today, and what
// Find offers when nothing has the words typed. Where no site is chosen, or the person can make nothing in the one that is,
// the button asks which site first.
import { useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { Dialog, Heading, Label, Modal, ModalOverlay, Radio, RadioGroup } from "react-aria-components";
import { mayRun, useAccessIn, useApp, useSite, useWorkingIn } from "../../app.js";
import { Button } from "../../components/ui.js";
import type { SuggestedParent } from "../../editor/CreateEntry.js";
import { useI18n } from "../../i18n/i18n.js";
import { siteLabelOf } from "../../model/site.js";
import { needsSite, type FormModel, type TypeDef } from "../../model/form.js";
import { createPlace, mayCreate, mayCreateUnder } from "../../model/rights.js";
import { NewEntryDialog } from "./NewEntry.js";
import { useMounts } from "./mounts.js";
import { canPlace, childTypesFor, newTypesFor } from "./rules.js";
import { useOpenEntry, useTreeScope } from "./scope.js";
import { TOP, treeStoreFor } from "./treeStore.js";

/**
 * Any type the person may make here, what goes under the page on the stage first. `pagesOnly` leaves out what isn't a page. `open` is null where they can't make a
 * page, or no site is chosen; `dialog` is drawn wherever the caller is.
 */
export function useNewPage(model: FormModel | null, site: string | null, onCreated: () => void, pagesOnly = false): { open: ((title?: string) => void) | null; dialog: ReactNode; isOpen: boolean } {
  const { t, lang } = useI18n();
  const { api } = useApp();
  const openId = useOpenEntry();
  const chosen = useSite();
  const tree = useTreeScope(site ?? "");
  const access = useAccessIn(tree.changeset);
  // In another site than the chosen one, that site's own default locale.
  const locale = site === null || site === chosen.site ? tree.locale : (chosen.sites.find((s) => s.id === site)?.defaultLocale ?? null);
  const scope = useMemo(() => ({ ...tree, locale }), [tree, locale]);
  const mounted = useMounts(model, scope, site !== null);
  const [suggested, setSuggested] = useState<SuggestedParent | null>(null);
  const [title, setTitle] = useState<string | undefined>(undefined);
  const [creating, setCreating] = useState(false);
  if (model === null || site === null) return { open: null, dialog: null, isOpen: false };
  const { pages, entries } = newTypesFor(model, scope.site, (type) => mayCreate(access.data, scope.site, type));
  const types = pagesOnly ? pages : [...pages, ...entries];
  if (!mayRun(access.data, "entries.create") || types.length === 0) return { open: null, dialog: null, isOpen: false };
  /**
   * The page on the stage where the person may make something under it, else the page it is under, else a section of their own the tree has read,
   * else the site's one top page. None: the dialog's list begins with their own section.
   */
  const suggest = (): SuggestedParent | null => {
    const store = treeStoreFor(api, scope);
    const open = openId === null ? undefined : store.node(openId);
    const above = open === undefined ? undefined : store.node(store.find(open.id)?.parent ?? "");
    const top = store.level(TOP)?.items ?? [];
    const own = pages.flatMap((type) => createPlace(access.data, scope.site, type).under).map((id) => store.node(id));
    const takes = (id: string, of: string) => [...mounted(id), ...childTypesFor(model, of, scope.site)].some((type) => mayCreateUnder(access.data, scope.site, type, [id, ...store.above(id)]));
    const node = [open, above, ...own, top.length === 1 ? top[0] : undefined].find((n) => n !== undefined && takes(n.id, n.type));
    return node ? { id: node.id, type: node.type, label: node.title ?? t("entry.untitled"), above: store.above(node.id) } : null;
  };
  // What is listed under the page first, then what goes under it, the other pages, and the rest.
  const order = (type: TypeDef) => (suggested !== null && mounted(suggested.id).includes(type) ? 0 : suggested !== null && canPlace(model, type.key, suggested.type) ? 1 : pages.includes(type) ? 2 : 3);
  return {
    isOpen: creating,
    open: (named) => {
      setSuggested(suggest());
      setTitle(named);
      setCreating(true);
    },
    dialog: (
      <NewEntryDialog
        isOpen={creating}
        onClose={() => setCreating(false)}
        onCreated={(id) => {
          void treeStoreFor(api, scope).keep(id);
          onCreated();
        }}
        types={[...types].sort((a, b) => order(a) - order(b))}
        scope={{ model, ...scope }}
        suggested={suggested ?? undefined}
        title={title}
        heading={site === chosen.site && !chosen.allSites ? t("content.tree.newTop") : t("content.new.inSite", { site: siteLabelOf(chosen.sites, site, lang) })}
      />
    ),
  };
}

/** The sites the person may make something in: first those with something of their own, else any they read, for what all sites share. */
function useSitesForNew(model: FormModel): readonly string[] {
  const access = useAccessIn(useWorkingIn().changeset).data;
  const { sites } = useSite();
  return useMemo(() => {
    if (access === undefined || !mayRun(access, "entries.create")) return [];
    const readable = sites.filter((s) => access.sites.some((own) => own.site === s.id)).map((s) => s.id);
    const makes = (site: string) => {
      const { pages, entries } = newTypesFor(model, site, (type) => mayCreate(access, site, type));
      return [...pages, ...entries];
    };
    const own = readable.filter((site) => makes(site).some(needsSite));
    return own.length > 0 ? own : readable.filter((site) => makes(site).length > 0).slice(0, 1);
  }, [model, access, sites]);
}

/** The button; nothing for someone who can't make anything anywhere. `site` is null under All sites. */
export function NewPage({ model, site, variant = "secondary", testId = "new-page", onPick, onOpenChange }: { model: FormModel; site: string | null; variant?: "primary" | "secondary"; testId?: string; onPick: () => void; onOpenChange?: (open: boolean) => void }) {
  const { t } = useI18n();
  const { open, dialog, isOpen } = useNewPage(model, site, onPick);
  // Whoever draws the button keeps it while its dialog is open.
  useEffect(() => {
    if (!isOpen) return;
    onOpenChange?.(true);
    return () => onOpenChange?.(false);
  }, [isOpen, onOpenChange]);
  const sites = useSitesForNew(model);
  const [asking, setAsking] = useState(false);
  // Each press begins again.
  const [elsewhere, setElsewhere] = useState<{ site: string; press: number } | null>(null);
  if (open === null && sites.length === 0) return null;
  const go = (to: string) => {
    setAsking(false);
    setElsewhere((before) => ({ site: to, press: (before?.press ?? 0) + 1 }));
  };
  const press = () => (open !== null ? open() : sites.length === 1 ? go(sites[0]!) : setAsking(true));
  return (
    <>
      <Button variant={variant} icon="plus" className="site-new" onPress={press} data-testid={testId}>
        {t("content.tree.newTop")}
      </Button>
      {dialog}
      <WhichSite isOpen={asking} sites={sites} onClose={() => setAsking(false)} onPick={go} />
      {elsewhere !== null && open === null ? <NewElsewhere key={elsewhere.press} model={model} site={elsewhere.site} onPick={onPick} /> : null}
    </>
  );
}

/** New content in a site that isn't the chosen one: open as it is drawn. */
function NewElsewhere({ model, site, onPick }: { model: FormModel; site: string; onPick: () => void }) {
  const { open, dialog } = useNewPage(model, site, onPick);
  const start = useRef(open);
  useEffect(() => start.current?.(), []);
  return dialog;
}

function WhichSite({ isOpen, sites, onClose, onPick }: { isOpen: boolean; sites: readonly string[]; onClose: () => void; onPick: (site: string) => void }) {
  const { t, lang } = useI18n();
  const known = useSite().sites;
  const [choice, setChoice] = useState<string | null>(null);
  const chosen = choice !== null && sites.includes(choice) ? choice : (sites[0] ?? "");
  return (
    <ModalOverlay className="modal-overlay" isOpen={isOpen} onOpenChange={(open) => (open ? undefined : onClose())} isDismissable>
      <Modal className="modal modal-wide">
        <Dialog className="dialog" data-testid="new-which-site">
          <Heading slot="title" className="dialog-title">
            {t("content.tree.newTop")}
          </Heading>
          <form
            className="create-step"
            onSubmit={(e) => {
              e.preventDefault();
              onPick(chosen);
            }}
          >
            <RadioGroup className="radio-group" value={chosen} onChange={setChoice}>
              <Label className="field-label">{t("content.new.whichSite")}</Label>
              {sites.map((id) => (
                <Radio key={id} value={id} className="radio-card">
                  <span className="radio-dot" aria-hidden="true" />
                  <span className="radio-text">
                    <span className="radio-label">{siteLabelOf(known, id, lang)}</span>
                  </span>
                </Radio>
              ))}
            </RadioGroup>
            <div className="dialog-actions">
              <Button onPress={onClose}>{t("common.cancel")}</Button>
              <Button type="submit" variant="primary">
                {t("content.new.next")}
              </Button>
            </div>
          </form>
        </Dialog>
      </Modal>
    </ModalOverlay>
  );
}
