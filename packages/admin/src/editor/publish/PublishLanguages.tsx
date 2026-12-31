// The languages of the entry the publish dialog is about (docs/spec/13-admin.md#publishing), each by its own dry run: the ready ones
// with changes can be ticked, the others say why not, with a link to the field where the core names one. Only what the person ticks
// goes out. The fields all languages share go along, and are said on a line of their own.
import { Link } from "@tanstack/react-router";
import { useId } from "react";
import { useAdminClient, useIsMe } from "../../app.js";
import { errorText } from "../../api.js";
import { Button, CheckboxField, RelativeTime } from "../../components/ui.js";
import { useI18n } from "../../i18n/i18n.js";
import { actorWithClient } from "../../model/review.js";
import { holderName } from "../lease.js";
import type { LanguageCheck, Languages } from "./checks.js";

const NEEDS = ["requiredRefNotLive", "parentNotLive", "targetLanguageMissing", "refNotLive"];

/** The field a problem's pointer is in. */
function fieldOf(pointer: string | null | undefined): string | null {
  return pointer?.startsWith("/fields/") ? (pointer.split("/")[2] ?? null) : null;
}

export function PublishLanguages({
  id,
  entry,
  locales,
  open,
  languages,
  ticked,
  onChange,
  isDisabled,
}: {
  /** `{id}-note` is the line that says why nothing can go out. */
  id: string;
  entry: string;
  locales: readonly string[];
  /** The language the person has open: its row says no more of who edited it than the form does. */
  open: string | null;
  languages: Languages;
  ticked: ReadonlySet<string>;
  onChange: (ticked: ReadonlySet<string>) => void;
  isDisabled: boolean;
}) {
  const { t } = useI18n();
  const { checks, chosen, shared } = languages;
  const ready = locales.filter((locale) => canGo(checks.get(locale)));
  const isUnready = locales.some((locale) => checks.get(locale)?.ready === false);
  const wasLive = [...checks.values()].some((check) => check.everLive === true);
  const note =
    chosen.length > 0
      ? null
      : shared && wasLive
        ? ({ kind: "shared", text: t("publish.languages.sharedOnly") } as const)
        : ready.length > 0
          ? ({ kind: "unchosen", text: t("publish.languages.unchosen") } as const)
          : isUnready
            ? ({ kind: "none", text: t("publish.languages.noneReady") } as const)
            : ({ kind: "empty", text: t("publish.languages.nonePending") } as const);
  return (
    <fieldset className="publish-languages" data-testid="publish-languages">
      <legend className="field-label">{t("publish.languages")}</legend>
      <p className="field-hint">{t("publish.languages.text")}</p>
      <ul className="publish-language-list">
        {locales.map((locale) => (
          <LanguageRow
            key={locale}
            entry={entry}
            locale={locale}
            isOpen={locale === open}
            check={checks.get(locale)}
            isTicked={ticked.has(locale)}
            onTick={(on) => onChange(new Set(on ? [...ticked, locale] : [...ticked].filter((l) => l !== locale)))}
            isDisabled={isDisabled}
          />
        ))}
      </ul>
      {ready.length > 1 ? (
        <Button size="sm" onPress={() => onChange(new Set(ready))} isDisabled={isDisabled || ready.every((locale) => ticked.has(locale))} data-testid="publish-languages-ready">
          {t("publish.languages.tickReady")}
        </Button>
      ) : null}
      <SharedFieldsLine languages={languages} locales={locales} />
      {note === null ? null : (
        <p className="field-hint" id={`${id}-note`} data-testid={`publish-languages-${note.kind}`}>
          {note.text}
        </p>
      )}
    </fieldset>
  );
}

/** The languages on the site that get the changes in the shared fields, whichever are ticked. */
export function SharedFieldsLine({ languages, locales }: { languages: Languages; locales: readonly string[] }) {
  const { t, list, languageName } = useI18n();
  const live = locales.filter((locale) => languages.checks.get(locale)?.live === true);
  if (!languages.shared || live.length === 0) return null;
  return <p data-testid="publish-languages-shared-fields">{t("publish.languages.shared", { languages: list(live.map((locale) => languageName(locale, true))) })}</p>;
}

const canGo = (check: LanguageCheck | undefined) => check?.ready === true && check.pending;

function LanguageRow({ entry, locale, isOpen, check, isTicked, onTick, isDisabled }: { entry: string; locale: string; isOpen: boolean; check: LanguageCheck | undefined; isTicked: boolean; onTick: (on: boolean) => void; isDisabled: boolean }) {
  const i18n = useI18n();
  const { t } = i18n;
  const id = useId();
  const isMe = useIsMe();
  const adminClient = useAdminClient();
  const goes = canGo(check);
  const why = goes ? null : reasonFor(check, entry, locale, i18n);
  const holders = (check?.leases ?? []).filter((lease) => !isMe(lease.actor));
  const edited = check?.pending === true && !isOpen ? check.edited : null;
  const notYet = check?.everLive === false;
  const hasAbout = edited !== null || notYet;
  const describedBy = [hasAbout ? `${id}-about` : null, why ? `${id}-why` : null, holders.length > 0 ? `${id}-lease` : null].filter((part) => part !== null).join(" ");
  return (
    <li className="publish-language" data-locale={locale} data-ready={goes ? "true" : "false"} data-testid={`publish-language-${locale}`}>
      <CheckboxField isSelected={goes && isTicked} onChange={onTick} isDisabled={!goes || isDisabled} {...(describedBy ? { describedBy } : {})}>
        {i18n.languageName(locale)}
      </CheckboxField>
      {hasAbout ? (
        <p className="muted publish-row-meta publish-language-about" id={`${id}-about`} data-testid={`publish-language-about-${locale}`}>
          {notYet ? <span>{t("publish.languages.notYet")}</span> : null}
          {edited ? (
            <span>
              {actorWithClient(edited.by, i18n, adminClient)}, <RelativeTime value={edited.at} />
            </span>
          ) : null}
        </p>
      ) : null}
      {why === null ? null : (
        <p className="field-hint publish-language-why" id={`${id}-why`} data-testid={`publish-language-left-out-${locale}`}>
          {why.field === null ? (
            why.text
          ) : (
            <Link to="/entries/$id" params={{ id: entry }} search={{ locale, field: why.field }} className="text-link">
              {why.text}
            </Link>
          )}
        </p>
      )}
      {holders.length > 0 ? (
        <p className="field-hint publish-language-why" id={`${id}-lease`} data-testid={`publish-language-lease-${locale}`}>
          {t("publish.languages.editing", { name: i18n.list([...new Set(holders.map((lease) => holderName(lease, t, adminClient)))]) })}
        </p>
      ) : null}
    </li>
  );
}

/** Why a language can't be ticked, and the field to go to. */
function reasonFor(check: LanguageCheck | undefined, entry: string, locale: string, i18n: ReturnType<typeof useI18n>): { text: string; field: string | null } {
  const { t } = i18n;
  if (check?.ready === true) return { text: t("publish.languages.noChanges"), field: null };
  const error = check?.error ?? null;
  const errors = (error?.fieldErrors ?? []).filter((e) => (e.entry === undefined || e.entry === entry) && (e.locale === locale || !e.locale));
  const conflict = errors.find((e) => e.code === "fieldConflict");
  if (conflict !== undefined || check?.conflicts === true) return { text: t("publish.languages.conflict"), field: fieldOf(conflict?.pointer) };
  if (error === null) return { text: t("publish.languages.notReady"), field: null };
  const missing = errors.filter((e) => e.code === "requiredMissing");
  if (missing.length > 0) return { text: t("publish.languages.missing", { count: missing.length }), field: fieldOf(missing[0]!.pointer) };
  const first = errors[0];
  const code = first?.code ?? error.reason ?? "";
  const field = fieldOf(first?.pointer);
  if (code === "missingPermission") return { text: t("publish.languages.noPermission"), field };
  if (NEEDS.includes(code)) return { text: t("publish.languages.refNotLive"), field };
  return { text: first !== undefined ? errorText(first, i18n, null) : (error.detail ?? t("publish.languages.notReady")), field };
}
