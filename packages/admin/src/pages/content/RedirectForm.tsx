// A new redirect at the top of the list (docs/spec/13-admin.md#redirects): the address it is from, where it leads (a page
// from the picker, which it follows when that moves, or a typed address) and its kind. It is created as a draft where the
// person's edits go; what the core refuses shows under the form, with what was typed kept.
import { useId, useState } from "react";
import { ProblemNotice } from "../../components/Problem.js";
import { Button, SelectField, TextInputField } from "../../components/ui.js";
import { EntryPicker, type Picked } from "../../editor/Picker.js";
import { useI18n } from "../../i18n/i18n.js";
import { allowedIn, type FormModel, type TypeDef } from "../../model/form.js";
import { pathOfAddress, REDIRECT_STATUSES, type RedirectStatus } from "../../model/redirects.js";
import { useCreateRedirect, type CreatedRedirect } from "./createRedirect.js";

export function RedirectForm({
  model,
  type,
  site,
  locales,
  from: given,
  locale: givenLocale,
  onCreated,
  onCancel,
}: {
  model: FormModel;
  type: TypeDef;
  site: string;
  /** The site's locales when each is on a host of its own, where the address doesn't say its locale; empty elsewhere. */
  locales: readonly string[];
  /** The address filled in, as a redirect's `from` is written. */
  from: string;
  locale: string | null;
  onCreated: (made: CreatedRedirect, from: string) => void;
  onCancel: () => void;
}) {
  const i18n = useI18n();
  const { t } = i18n;
  const heading = useId();
  const [from, setFrom] = useState(given);
  const [locale, setLocale] = useState(givenLocale ?? locales[0] ?? null);
  const [page, setPage] = useState<Picked | null>(null);
  const [href, setHref] = useState("");
  const [status, setStatus] = useState<RedirectStatus>("301");
  const [picking, setPicking] = useState(false);
  const { create, error, busy, changeset } = useCreateRedirect(type, site);
  const pages = [...model.types.values()].filter((ty) => (ty.kind === "page" || ty.hasRoute) && allowedIn(ty, site)).map((ty) => ty.key);
  const gone = status === "410";
  const ready = from.trim().length > 0 && (gone || page !== null || href.trim().length > 0);
  const submit = async () => {
    const made = await create({
      from,
      to: gone ? undefined : page ? { id: page.id, type: page.type } : { href: href.trim() },
      status: Number(status),
      fromLocale: locales.length > 0 ? locale : null,
    });
    if (made) onCreated(made, pathOfAddress(from));
  };
  return (
    <form
      className="redirect-add"
      aria-labelledby={heading}
      aria-busy={busy}
      data-testid="redirect-add"
      onKeyDown={(event) => {
        if (event.key === "Escape" && !event.defaultPrevented && !picking) onCancel();
      }}
      onSubmit={(event) => {
        event.preventDefault();
        if (ready && !busy) void submit();
      }}
    >
      <h2 id={heading} className="visually-hidden">
        {t("redirects.new")}
      </h2>
      <div className="redirect-add-fields" data-locales={locales.length > 0 ? "" : undefined}>
        <TextInputField label={t("redirects.col.from")} value={from} onChange={setFrom} placeholder="/old-address" description={t("redirects.from.hint")} autoFocus={given === ""} />
        {locales.length > 0 && locale !== null ? (
          <SelectField label={t("content.filter.locale")} value={locale} onChange={setLocale} options={locales.map((l) => ({ id: l, label: i18n.languageName(l) }))} />
        ) : null}
        {gone ? (
          <div className="redirect-target">
            <div className="field">
              <span className="field-label">{t("redirects.col.to")}</span>
              <span className="field-description" data-testid="redirect-gone">{t("redirects.to.goneHint")}</span>
            </div>
          </div>
        ) : (
          <div className="redirect-target">
            {page ? (
              <div className="field">
                <span className="field-label">{t("redirects.col.to")}</span>
                <span className="redirect-page" data-testid="redirect-page">
                  <strong>{page.title ?? t("entry.untitled")}</strong>
                  <Button size="sm" variant="quiet" icon="close" aria-label={t("redirects.page.clear")} onPress={() => setPage(null)} />
                </span>
                <span className="field-description">{t("redirects.page.hint")}</span>
              </div>
            ) : (
              <TextInputField label={t("redirects.col.to")} value={href} onChange={setHref} placeholder="https://" description={t("redirects.to.hint")} autoFocus={given !== ""} />
            )}
            <Button onPress={() => setPicking(true)} data-testid="redirect-pick">
              {t(page ? "stats.redirect.change" : "stats.redirect.choose")}
            </Button>
          </div>
        )}
        <SelectField label={t("redirects.col.kind")} value={status} onChange={setStatus} options={REDIRECT_STATUSES.map((s) => ({ id: s, label: t(`redirects.status.${s}`) }))} />
      </div>
      {error ? <ProblemNotice error={error} changeset={changeset} /> : null}
      <div className="redirect-add-foot">
        <p className="muted">{t(changeset ? "picker.create.whereChangeset" : "picker.create.whereShared")}</p>
        <Button variant="quiet" onPress={onCancel}>
          {t("common.cancel")}
        </Button>
        {/* Not `isPending`: its announcement is named by the button, which is gone once the redirect is made. */}
        <Button type="submit" variant="primary" isDisabled={!ready}>
          {t("redirects.create")}
        </Button>
      </div>
      <EntryPicker isOpen={picking} onOpenChange={setPicking} targets={pages} model={model} changeset={changeset} title={t("stats.redirect.pickerTitle")} site={site} mayCreate={false} onPick={setPage} />
    </form>
  );
}
