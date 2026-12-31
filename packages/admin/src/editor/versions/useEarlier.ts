// An earlier version of the open entry (docs/spec/13-admin.md#saving): the one chosen in the history, what bringing it back
// would change in the draft, and bringing back all of it, one of its parts or one field. The language's text and the shared
// fields go in one write, which the core does or refuses whole. What it changes is the restore's own dry run, so what
// the page marks is what a press does; where the two are refused together, each is asked alone, so one can still be
// brought back. A restore is a write like any other: what was typed is written first, and when the
// draft isn't the one the person saw the differences of, nothing is written and the new differences show. Undo writes
// back what the restored fields held, through the session, and keeps what anyone changed in them since. Holds no rule.
import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { useCallback, useMemo, useRef, useState } from "react";
import { isAroniaError, type JsonValue } from "@aronia-cms/client";
import { confirmed, dryRun, dryRunOutdated } from "../../confirmation.js";
import { useAdminClient, useApp } from "../../app.js";
import { useLayerFor } from "../../components/WorkingIn.js";
import { fieldNameOf } from "../../components/FieldDiff.js";
import type { ToastMessage } from "../../components/Toast.js";
import { useI18n, type I18n } from "../../i18n/i18n.js";
import { listEntryChanges, type EntryChange } from "../../model/changes.js";
import { isObject, topField, type Change, type JsonObject } from "../../model/diff.js";
import type { FormModel, TypeDef } from "../../model/form.js";
import type { EntryDiff } from "../../pages/changeset/decision.js";
import { useSteps, type Steps } from "../../pages/review/steps.js";
import type { FormClaims } from "../claims.js";
import { namesOf } from "../lease.js";
import type { EditorSession, EditorTarget } from "../session.js";
import { partsOf, type VersionPart } from "./parts.js";
import type { Version } from "./versionPage.js";

/** A field that differs, with the changes in it, in reading order. */
export interface DifferingField {
  field: string;
  label: string;
  keys: string[];
  /** Shared by the entry's languages, of which it has more than the open one. */
  shared: boolean;
}

/** One part of the version (the language's text, or the shared fields) against the draft. */
export interface DifferingPart {
  part: VersionPart;
  changes: readonly Change[];
  /** Why it can't be brought back; null when it can (or the person may bring back nothing). */
  refused: unknown;
}

export interface Differences {
  /** Which version they are of, against the draft at which revision. */
  version: string;
  revision: number;
  parts: readonly DifferingPart[];
  /** Why no part of it can be brought back; null when one can (or the person may bring back nothing). */
  refused: unknown;
}

export interface Earlier {
  version: Version | null;
  /** The versions listed when it was chosen, newest first. */
  versions: readonly Version[];
  choose: (version: Version, versions: readonly Version[]) => void;
  /** Back to the draft. */
  close: () => void;
  /** Null while they are read. */
  differences: Differences | null;
  /** Why they couldn't be read. */
  error: unknown;
  diff: EntryDiff | null;
  changes: readonly EntryChange[];
  fields: readonly DifferingField[];
  steps: Steps;
  textRef: React.RefObject<HTMLElement | null>;
  mayBringBack: boolean;
  /** The entry's other languages, which its shared fields change too. */
  others: readonly string[];
  /** Whether to ask which parts first: both differ, one is refused, or the shared fields change other languages too. */
  asks: boolean;
  /** Brings back these parts, all of each. */
  bringBack: (parts: readonly DifferingPart[]) => void;
  /** Brings back one field. */
  bringBackField: (field: string) => void;
  busy: boolean;
  /** Why bringing it back didn't work; `moved`: the draft changed since its differences were shown. */
  problem: unknown;
  moved: boolean;
  /** Who has fields of the draft, which keeps the version from being brought back, and taking over from them, which does it. */
  held: { names: string; takeOver: () => void } | null;
  message: ToastMessage | null;
  closeMessage: () => void;
}

/** What a part is called: the language it is the text of, or the shared fields. */
export function partName(part: VersionPart, { t, languageName }: Pick<I18n, "t" | "languageName">): string {
  return part.locale === null ? t("history.sharedFields") : t("version.partText", { language: languageName(part.locale, true) });
}

/** The parts as entries.restoreVersion takes them: one, and the other with it. */
function versionsOf(parts: readonly VersionPart[]): { version: string; with?: string } {
  const [first, second] = parts;
  return { version: first!.id, ...(second ? { with: second.id } : {}) };
}

/** The draft changed since the person saw what bringing the version back does. */
class DraftMoved extends Error {}

export function useEarlier({ session, target, type, model, title, mayBringBack, withWhole }: { session: EditorSession; target: EditorTarget; type: TypeDef; model: FormModel; title: string; mayBringBack: boolean; withWhole: FormClaims["withWhole"] }): Earlier {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const [chosen, setChosen] = useState<{ version: Version; versions: readonly Version[] } | null>(null);
  const version = chosen?.version ?? null;
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<unknown>(null);
  const [moved, setMoved] = useState(false);
  const [held, setHeld] = useState<Earlier["held"]>(null);
  const adminClient = useAdminClient();
  const [message, setMessage] = useState<ToastMessage | null>(null);
  const messages = useRef(0);
  const say = (text: string, action?: ToastMessage["action"]) => setMessage({ id: ++messages.current, text, action });
  const layerFor = useLayerFor();
  const layer = target.changeset ? { changeset: target.changeset } : { target: "shared" };
  const { revision } = session.buffer;
  const isShared = useCallback((path: string) => type.localized && type.fields.find((f) => f.key === topField(path))?.localized !== true, [type]);
  const languages = type.localized && target.locale !== null ? (session.sys.locales ?? []) : [];
  const others = useMemo(() => languages.filter((l) => l !== target.locale), [languages.join(","), target.locale]);
  const read = useQuery({
    queryKey: ["history", target.entry, "earlier", version?.id ?? null, target.changeset, mayBringBack, revision],
    enabled: version !== null,
    retry: false,
    placeholderData: keepPreviousData,
    queryFn: async (): Promise<Differences> => {
      const { id } = version!;
      const whole = partsOf(version!);
      const compared = async (part: VersionPart, refused: unknown): Promise<DifferingPart> => {
        const result = await api.call("entries.diff", { entry: target.entry, from: "draft", to: part.id, ...(part.locale ? { locale: part.locale } : {}), ...(target.changeset ? { changeset: target.changeset } : {}) });
        return { part, changes: result.parts.flatMap((p) => p.changes), refused };
      };
      if (!mayBringBack) return { version: id, revision, parts: await Promise.all(whole.map((part) => compared(part, null))), refused: null };
      const tried = async (parts: readonly VersionPart[]) => (await api.call("entries.restoreVersion", { entry: target.entry, ...versionsOf(parts), ...layer, baseRevision: revision }, { dryRun: true })).changes;
      try {
        const changes = await tried(whole);
        return { version: id, revision, parts: whole.map((part) => ({ part, changes: whole.length === 1 ? changes : changes.filter((c) => isShared(c.path) === (part.locale === null)), refused: null })), refused: null };
      } catch (err) {
        if (whole.length === 1) return { version: id, revision, parts: [await compared(whole[0]!, err)], refused: err };
        const parts = await Promise.all(whole.map((part) => tried([part]).then((changes): DifferingPart => ({ part, changes, refused: null }), (why: unknown) => compared(part, why))));
        return { version: id, revision, parts, refused: parts.some((p) => p.refused === null && p.changes.length > 0) ? null : err };
      }
    },
  });
  const differences = version !== null && read.data?.version === version.id ? read.data : null;
  const diff = useMemo(
    (): EntryDiff | null =>
      differences === null || version === null
        ? null
        : { entry: target.entry, type: type.key, title, created: false, parts: differences.parts.map((p) => ({ locale: p.part.locale, changes: [...p.changes], conflicts: [] })), changes: [], visibility: null },
    [differences, version, target.entry, type.key, title],
  );
  const changes = useMemo(() => (diff ? listEntryChanges(diff, model) : []), [diff, model]);
  const fields = useMemo((): DifferingField[] => {
    const out = new Map<string, DifferingField>();
    for (const change of changes) {
      const field = topField(change.path);
      const known = out.get(field);
      if (known) known.keys.push(change.key);
      else out.set(field, { field, label: fieldNameOf(model, type.key, field, t), keys: [change.key], shared: others.length > 0 && isShared(field) });
    }
    return [...out.values()];
  }, [changes, model, type.key, t, others, isShared]);
  const textRef = useRef<HTMLElement>(null);
  const steps = useSteps({ entry: version?.id ?? "", asked: version?.id ?? null, changes, start: null, neighbour: () => null, onEntry: () => undefined, container: () => textRef.current, shown: "text" });

  const close = () => {
    setChosen(null);
    setHeld(null);
    setProblem(null);
    setMoved(false);
  };
  const choose = (next: Version, versions: readonly Version[]) => {
    setChosen({ version: next, versions });
    setHeld(null);
    setProblem(null);
    setMoved(false);
    setMessage(null);
    // What was typed is part of the draft the version is compared with.
    void session.flush();
  };

  const undo = (held: ReadonlyMap<string, { before: JsonValue | undefined; after: JsonValue | undefined }>) => {
    if (session.readOnly) return say(t("version.undoNot"));
    const wrote = session.takeBack(held).length > 0;
    void session.flush();
    say(t(wrote ? "version.undone" : "version.undoNothing"));
  };
  const restore = (parts: readonly DifferingPart[], field: string | null, takeOver = false) => {
    if (version === null || differences === null || busy || parts.length === 0) return;
    const tops = field === null ? [...new Set(parts.flatMap((p) => p.changes.map((c) => topField(c.path))))] : [field];
    // Said of the part alone where the other was left as it is in the draft.
    const left = differences.parts.some((p) => p.changes.length > 0 && !parts.includes(p));
    const label = fields.find((f) => f.field === field)?.label ?? field;
    let before = session.buffer.server;
    let after: JsonObject = {};
    let restored = differences.revision;
    setBusy(true);
    setHeld(null);
    setProblem(null);
    setMoved(false);
    const write = () =>
      session.serverWrite(async (baseRevision) => {
        if (baseRevision !== differences.revision) throw new DraftMoved();
        before = session.buffer.server;
        const into = await layerFor(target.changeset, target.entry);
        const input = { entry: target.entry, ...versionsOf(parts.map((p) => p.part)), ...(into ? { changeset: into } : { target: "shared" }), baseRevision, ...(field === null ? {} : { fields: [field] }) };
        const { token } = await dryRun(api, "entries.restoreVersion", input);
        // What it left, as it was answered: a read after it may hold someone's later save, which isn't this one's to undo.
        const answer = await api.call("entries.restoreVersion", input, confirmed(token));
        const { entry } = answer;
        after = isObject(entry.fields) ? entry.fields : {};
        restored = entry.sys.revision;
        return answer;
      });
    // It writes where others may be writing: all of the draft's part is taken for it.
    withWhole(write, takeOver)
      .then(async (result) => {
        if (!result.done) return setHeld({ names: namesOf(result.others, i18n, adminClient), takeOver: () => restore(parts, field, true) });
        if (session.buffer.revision < restored) await session.reread();
        const held = new Map(tops.map((top) => [top, { before: before[top], after: after[top] }]));
        if (field === null) close();
        const when = i18n.dateTime(version.createdAt);
        say(field !== null ? t("version.broughtField", { field: label ?? "" }) : left ? t("version.broughtPart", { part: partName(parts[0]!.part, i18n), when }) : t("version.broughtBack", { when }), { label: t("version.undo"), run: () => undo(held) });
      })
      .catch((err: unknown) => {
        if (err instanceof DraftMoved || dryRunOutdated(err) || (isAroniaError(err) && (err.reason === "fieldConflict" || err.reason === "revisionMismatch"))) setMoved(true);
        else setProblem(err);
        void session.reread();
      })
      .finally(() => setBusy(false));
  };

  const differing = differences?.parts.filter((p) => p.changes.length > 0) ?? [];

  return {
    version,
    versions: chosen?.versions ?? [],
    choose,
    close,
    differences,
    error: read.isPlaceholderData ? null : read.error,
    diff,
    changes,
    fields,
    steps,
    textRef,
    mayBringBack,
    others,
    asks: differing.length > 1 || (others.length > 0 && differing.some((p) => p.part.locale === null)),
    bringBack: (parts) => restore(parts, null),
    bringBackField: (field) => restore(differing.filter((p) => p.changes.some((c) => topField(c.path) === field)), field),
    busy: busy || read.isPlaceholderData,
    problem,
    moved,
    held,
    message,
    closeMessage: () => setMessage(null),
  };
}
