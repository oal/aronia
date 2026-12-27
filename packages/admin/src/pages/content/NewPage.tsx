// New page (docs/spec/13-admin.md#content): the button in the panel's Site tab, on the welcome page and in Today, and what
// Find offers when nothing has the words typed.
import { useState, type ReactNode } from "react";
import { mayRun, useAccess, useApp } from "../../app.js";
import { Button } from "../../components/ui.js";
import type { SuggestedParent } from "../../editor/CreateEntry.js";
import { useI18n } from "../../i18n/i18n.js";
import { allowedIn, type FormModel } from "../../model/form.js";
import { mayChangeSomewhere } from "../../model/rights.js";
import { NewEntryDialog } from "./NewEntry.js";
import { canPlace, childTypesFor } from "./rules.js";
import { useOpenEntry, useTreeScope } from "./scope.js";
import { TOP, treeStoreFor } from "./treeStore.js";

/**
 * Any type the person may make here, under the page on the stage to begin with. `open` is null where they can't make a
 * page, or no site is chosen; `dialog` is drawn wherever the caller is.
 */
export function useNewPage(model: FormModel | null, site: string | null, onCreated: () => void): { open: ((title?: string) => void) | null; dialog: ReactNode } {
  const { t } = useI18n();
  const { api } = useApp();
  const access = useAccess();
  const openId = useOpenEntry();
  const scope = useTreeScope(site ?? "");
  const [suggested, setSuggested] = useState<SuggestedParent | null>(null);
  const [title, setTitle] = useState<string | undefined>(undefined);
  const [creating, setCreating] = useState(false);
  if (model === null || site === null) return { open: null, dialog: null };
  const types = [...model.types.values()].filter((type) => type.tree && allowedIn(type, scope.site) && mayChangeSomewhere(access.data, scope.site, type.key));
  if (!mayRun(access.data, "entries.create") || types.length === 0) return { open: null, dialog: null };
  /** The page on the stage where it takes pages, else the page it is under, else the site's one top page. */
  const suggest = (): SuggestedParent | null => {
    const store = treeStoreFor(api, scope);
    const open = openId === null ? undefined : store.node(openId);
    const above = open === undefined ? undefined : store.node(store.find(open.id)?.parent ?? "");
    const top = store.level(TOP)?.items ?? [];
    const node = [open, above, top.length === 1 ? top[0] : undefined].find((n) => n !== undefined && childTypesFor(model, n.type, scope.site).length > 0);
    return node ? { id: node.id, type: node.type, label: node.title ?? t("entry.untitled") } : null;
  };
  // Those that go under the suggested page first.
  const fits = (key: string) => (suggested !== null && canPlace(model, key, suggested.type) ? 0 : 1);
  return {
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
        types={[...types].sort((a, b) => fits(a.key) - fits(b.key))}
        scope={{ model, ...scope }}
        suggested={suggested ?? undefined}
        title={title}
        heading={t("content.tree.newTop")}
      />
    ),
  };
}

/** The button; nothing for someone who can't make a page here. */
export function NewPage({ model, site, variant = "secondary", testId = "new-page", onPick }: { model: FormModel; site: string; variant?: "primary" | "secondary"; testId?: string; onPick: () => void }) {
  const { t } = useI18n();
  const { open, dialog } = useNewPage(model, site, onPick);
  if (open === null) return null;
  return (
    <>
      <Button variant={variant} icon="plus" className="site-new" onPress={() => open()} data-testid={testId}>
        {t("content.tree.newTop")}
      </Button>
      {dialog}
    </>
  );
}
