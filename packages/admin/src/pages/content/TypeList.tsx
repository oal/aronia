// A type's entries (docs/spec/13-admin.md#content), listed on the stage (EntryList.tsx) with New in the bar.
import { useNavigate } from "@tanstack/react-router";
import { useState } from "react";
import type { AuthoringInput } from "@aronia-cms/client/authoring";
import { mayRun, useAccessIn, useSite, useWorkingIn } from "../../app.js";
import { BarSlot, useBreadcrumbs } from "../../components/frame.js";
import { ListFiltersButton } from "../../components/ListPanel.js";
import { PageHeader } from "../../components/ui.js";
import { useDocumentTitle, useI18n } from "../../i18n/i18n.js";
import { creationTarget, type CreationPlace } from "../../model/create.js";
import { typeLabel, type FormModel, type TypeDef } from "../../model/form.js";
import { mayCreate } from "../../model/rights.js";
import { activeFilters, EntryList, listFilters, type ListSearch } from "./EntryList.js";
import { NewEntryDialog } from "./NewEntry.js";
import { asNoun, NewInBar } from "./parts.js";

/** entries.find's input for a type's list. */
export function typeListInput(type: TypeDef, site: string | null, changeset: string | null, search: ListSearch): AuthoringInput<"entries.find"> {
  return {
    type: [type.key],
    ...((type.hasRoute || type.singleton) && site ? { site } : {}),
    ...listFilters(search),
    ...(changeset ? { changeset } : {}),
  };
}

export function TypeList({ model, type, search }: { model: FormModel; type: TypeDef; search: ListSearch }) {
  const { t } = useI18n();
  const navigate = useNavigate();
  const { site, sites, allSites, ready } = useSite();
  const { changeset } = useWorkingIn();
  const access = useAccessIn(changeset);
  const label = typeLabel(model, type.key);
  const place: CreationPlace = { from: "typeList", site: allSites ? null : site, locale: search.locale ?? sites.find((s) => s.id === site)?.defaultLocale ?? null };
  const canCreate = mayRun(access.data, "entries.create") && !type.singleton && creationTarget({ type, place, sites, sitesLoaded: ready, may: (of, at) => mayCreate(access.data, at, of) }).offered;
  useDocumentTitle(label);
  useBreadcrumbs([{ label: t("nav.content"), to: "/content" }, { label }]);
  const [creating, setCreating] = useState(false);
  const heading = t("content.list.newOf", { type: asNoun(label) });
  return (
    <div className="type-list">
      <PageHeader title={label} lede={changeset ? t("content.list.ledeChangeset") : t("content.list.lede")} actions={<ListFiltersButton active={activeFilters(search)} />} />
      <EntryList
        model={model}
        name={label}
        input={typeListInput(type, site, changeset, search)}
        search={search}
        onSearch={(next) => void navigate({ to: "/content/types/$type", params: { type: type.key }, search: next, replace: true })}
        empty={t("content.list.empty", { type: label })}
        localized={type.localized}
        deletable
        testId="type-list"
      />
      <BarSlot place="action">{canCreate ? <NewInBar label={heading} onPress={() => setCreating(true)} /> : null}</BarSlot>
      <NewEntryDialog isOpen={creating} onClose={() => setCreating(false)} types={[type]} scope={{ model, site: place.site, changeset, locale: place.locale }} heading={heading} />
    </div>
  );
}
