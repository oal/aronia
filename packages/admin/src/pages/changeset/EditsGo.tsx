// Where an entry's edits go when it leaves a changeset (docs/spec/13-admin.md#changesets): into the shared draft
// (changesets.removeEntry with move), or away. The first is chosen until the person chooses the other, which has a button of
// its own colour and words. What the core will leave out or mark is said here, from its warnings or from what can be read.
import { Label, Radio, RadioGroup, Text } from "react-aria-components";
import type { AuthoringResult } from "@aronia-cms/client/authoring";
import { Notice } from "../../components/ui.js";
import { useI18n, type I18n } from "../../i18n/i18n.js";
import type { FormModel } from "../../model/form.js";
import { restricted, whoLabel } from "../../model/visibility.js";

type Held = AuthoringResult<"changesets.get">["entries"][number];
type Warnings = AuthoringResult<"changesets.removeEntry">["warnings"];

export type EditsGo = "keep" | "discard";

/** What of an entry doesn't go into the shared draft as it is: structural changes left out, and fields both sides changed. */
export interface NotAsItIs {
  leftOut: readonly string[];
  fields: readonly string[];
}

/** As the core said it, in the warnings of the call or of its dry run. */
export function notAsItIs(warnings: Warnings | null | undefined): NotAsItIs {
  const under = (code: string, prefix: string) => [...new Set((warnings ?? []).flatMap((w) => (w.code === code && w.path?.startsWith(prefix) ? [w.path.slice(prefix.length)] : [])))];
  return { leftOut: under("changeLeftOut", "/changes/"), fields: under("fieldConflict", "/fields/") };
}

export type WiderReaders = NonNullable<NonNullable<Warnings>[number]["readers"]>;

/** Who may read the entry now and afterwards, when keeping its edits lets more people read it. */
export function widerReaders(warnings: Warnings | null | undefined): WiderReaders | null {
  return (warnings ?? []).find((w) => w.code === "widerReaders")?.readers ?? null;
}

const CHANGE_TEXT = { move: "editsGo.leftOut.move", visibility: "editsGo.leftOut.visibility", unpublish: "editsGo.leftOut.unpublish", delete: "editsGo.leftOut.delete", publishUntil: "editsGo.leftOut.publishUntil" } as const;

/** Whether it is what the person was shown: the same readers now and afterwards, restricted by the same pages. */
export function sameReaders(one: WiderReaders, shown: WiderReaders | null): boolean {
  const key = (r: WiderReaders) => JSON.stringify([r.in, r.before, r.after, r.restrictedBy.map((p) => p.entry)]);
  return shown !== null && key(one) === key(shown);
}

/** The structural changes left out, in words. */
export function leftOutWords(kinds: readonly string[], { t }: Pick<I18n, "t">): string[] {
  return kinds.flatMap((kind) => (Object.hasOwn(CHANGE_TEXT, kind) ? [t(CHANGE_TEXT[kind as keyof typeof CHANGE_TEXT])] : []));
}

export interface EditsGoChoiceProps {
  entry: Held;
  /** What the edits are; without it only that they are its edits. */
  label?: string;
  /** Null: neither can be chosen yet. */
  value: EditsGo | null;
  onChange: (value: EditsGo) => void;
  /** Why the edits can't be kept, or can't be thrown away; null: they can. */
  keepStopped?: string | null;
  discardStopped?: string | null;
  isDisabled?: boolean;
}

export function EditsGoChoice({ entry, label, value, onChange, keepStopped = null, discardStopped = null, isDisabled = false }: EditsGoChoiceProps) {
  const { t } = useI18n();
  const choice = (key: EditsGo, label: string, text: string, stopped: string | null) => (
    <Radio value={key} className="radio-card" isDisabled={stopped !== null} data-testid={`edits-${key}`}>
      <span className="radio-dot" aria-hidden="true" />
      <span className="radio-text">
        <span className="radio-label">{label}</span>
        <Text slot="description" className="radio-description">
          {stopped ?? text}
        </Text>
      </span>
    </Radio>
  );
  return (
    <RadioGroup className="radio-group" value={value} onChange={(v) => onChange(v === "discard" ? "discard" : "keep")} isDisabled={isDisabled}>
      <Label className="field-label">{label ?? t("editsGo.label")}</Label>
      {choice("keep", t("editsGo.keep"), t("editsGo.keepText", { list: t("today.writing") }), keepStopped)}
      {choice("discard", t("editsGo.discard"), t(entry.created ? "editsGo.discardCreated" : "editsGo.discardText"), discardStopped)}
    </RadioGroup>
  );
}

/** That more people may read the entry in the shared draft, and what restricts it now. */
export function WiderReadersText({ readers, model }: { readers: WiderReaders; model: FormModel | undefined }) {
  const i18n = useI18n();
  const { t } = i18n;
  const words = [
    t(readers.in === "shared" ? "readers.shared" : "readers.changeset", { who: whoLabel(readers.before, model, i18n) }),
    restricted(readers.after) ? t("readers.some", { who: whoLabel(readers.after, model, i18n) }) : t("readers.anyone"),
    ...(readers.restrictedBy.length > 0 ? [t("readers.by", { pages: i18n.list(readers.restrictedBy.map((p) => p.title ?? t("entry.untitled"))) })] : []),
  ];
  return <p data-testid="wider-readers">{words.join(" ")}</p>;
}

/** What won't be in the shared draft as it was in the changeset; nothing when all of it will. `fields` are labels. */
export function NotAsItIsNotice({ leftOut, fields }: NotAsItIs) {
  const i18n = useI18n();
  const words = leftOutWords(leftOut, i18n);
  if (words.length === 0 && fields.length === 0) return null;
  return (
    <Notice tone="warning" testId="edits-not-as-is">
      {words.map((text) => (
        <p key={text}>{text}</p>
      ))}
      {fields.length > 0 ? <p>{i18n.t("editsGo.both", { fields: i18n.list(fields) })}</p> : null}
    </Notice>
  );
}
