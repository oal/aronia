// An earlier version of the open entry (docs/spec/13-admin.md#saving): the one chosen in the history, what bringing it back
// would change in the draft, and bringing back all of it or one field. What it changes is the restore's own dry run, so what
// the page marks is what a press does. A restore is a write like any other: what was typed is written first, and when the
// draft isn't the one the person saw the differences of, nothing is written and the new differences show. Undo writes
// back what the restored fields held, through the session, and keeps what anyone changed in them since. Holds no rule.
import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { useMemo, useRef, useState } from "react";
import { isAroniaError, type JsonValue } from "@aronia-cms/client";
import { dryRunOutdated } from "../../api.js";
import { useApp } from "../../app.js";
import { fieldNameOf } from "../../components/FieldDiff.js";
import type { ToastMessage } from "../../components/Toast.js";
import { useI18n } from "../../i18n/i18n.js";
import { listEntryChanges, type EntryChange } from "../../model/changes.js";
import { isObject, topField, type Change, type JsonObject } from "../../model/diff.js";
import type { FormModel, TypeDef } from "../../model/form.js";
import type { EntryDiff } from "../../pages/changeset/decision.js";
import { useSteps, type Steps } from "../../pages/review/steps.js";
import type { EditorSession, EditorTarget } from "../session.js";
import type { Version } from "./versionPage.js";

/** A field that differs, with the changes in it, in reading order. */
export interface DifferingField {
  field: string;
  label: string;
  keys: string[];
}

export interface Differences {
  /** Which version they are of, against the draft at which revision. */
  version: string;
  revision: number;
  changes: readonly Change[];
  /** Why the version can't be brought back whole; null when it can (or the person may bring back nothing). */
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
  /** Brings back one field, or all of it. */
  bringBack: (field: string | null) => void;
  busy: boolean;
  /** Why bringing it back didn't work; `moved`: the draft changed since its differences were shown. */
  problem: unknown;
  moved: boolean;
  message: ToastMessage | null;
  closeMessage: () => void;
}

/** The draft changed since the person saw what bringing the version back does. */
class DraftMoved extends Error {}

export function useEarlier({ session, target, type, model, title, mayBringBack }: { session: EditorSession; target: EditorTarget; type: TypeDef; model: FormModel; title: string; mayBringBack: boolean }): Earlier {
  const i18n = useI18n();
  const { t } = i18n;
  const { api } = useApp();
  const [chosen, setChosen] = useState<{ version: Version; versions: readonly Version[] } | null>(null);
  const version = chosen?.version ?? null;
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<unknown>(null);
  const [moved, setMoved] = useState(false);
  const [message, setMessage] = useState<ToastMessage | null>(null);
  const messages = useRef(0);
  const say = (text: string, action?: ToastMessage["action"]) => setMessage({ id: ++messages.current, text, action });
  const layer = target.changeset ? { changeset: target.changeset } : { target: "shared" };
  const { revision } = session.buffer;
  const read = useQuery({
    queryKey: ["history", target.entry, "earlier", version?.id ?? null, target.changeset, mayBringBack, revision],
    enabled: version !== null,
    retry: false,
    placeholderData: keepPreviousData,
    queryFn: async (): Promise<Differences> => {
      const { id, locale } = version!;
      let refused: unknown = null;
      if (mayBringBack) {
        try {
          const result = await api.call("entries.restoreVersion", { entry: target.entry, version: id, ...layer, baseRevision: revision }, { dryRun: true });
          return { version: id, revision, changes: result.changes, refused };
        } catch (err) {
          refused = err;
        }
      }
      const result = await api.call("entries.diff", { entry: target.entry, from: "draft", to: id, ...(locale ? { locale } : {}), ...(target.changeset ? { changeset: target.changeset } : {}) });
      return { version: id, revision, changes: result.parts.flatMap((p) => p.changes), refused };
    },
  });
  const differences = version !== null && read.data?.version === version.id ? read.data : null;
  const diff = useMemo(
    (): EntryDiff | null =>
      differences === null || version === null
        ? null
        : { entry: target.entry, type: type.key, title, created: false, parts: [{ locale: version.locale, changes: [...differences.changes], conflicts: [] }], changes: [], visibility: null },
    [differences, version, target.entry, type.key, title],
  );
  const changes = useMemo(() => (diff ? listEntryChanges(diff, model) : []), [diff, model]);
  const fields = useMemo((): DifferingField[] => {
    const out = new Map<string, DifferingField>();
    for (const change of changes) {
      const field = topField(change.path);
      const known = out.get(field);
      if (known) known.keys.push(change.key);
      else out.set(field, { field, label: fieldNameOf(model, type.key, field, t), keys: [change.key] });
    }
    return [...out.values()];
  }, [changes, model, type.key, t]);
  const textRef = useRef<HTMLElement>(null);
  const steps = useSteps({ entry: version?.id ?? "", changes, start: null, neighbour: () => null, onEntry: () => undefined, container: () => textRef.current, shown: "text" });

  const close = () => {
    setChosen(null);
    setProblem(null);
    setMoved(false);
  };
  const choose = (next: Version, versions: readonly Version[]) => {
    setChosen({ version: next, versions });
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
  const bringBack = (field: string | null) => {
    if (version === null || differences === null || busy) return;
    const tops = field === null ? [...new Set(differences.changes.map((c) => topField(c.path)))] : [field];
    const label = fields.find((f) => f.field === field)?.label ?? field;
    let before = session.buffer.server;
    let after: JsonObject = {};
    let restored = differences.revision;
    setBusy(true);
    setProblem(null);
    setMoved(false);
    session
      .serverWrite(async (baseRevision) => {
        if (baseRevision !== differences.revision) throw new DraftMoved();
        before = session.buffer.server;
        const input = { entry: target.entry, version: version.id, ...layer, baseRevision, ...(field === null ? {} : { fields: [field] }) };
        let token: string | null = null;
        await api.call("entries.restoreVersion", input, { dryRun: true, onConfirmToken: (tk) => (token = tk) });
        // What it left, as it was answered: a read after it may hold someone's later save, which isn't this one's to undo.
        const { entry } = await api.call("entries.restoreVersion", input, token === null ? {} : { confirmToken: token });
        after = isObject(entry.fields) ? entry.fields : {};
        restored = entry.sys.revision;
      })
      .then(async () => {
        if (session.buffer.revision < restored) await session.reread();
        const held = new Map(tops.map((top) => [top, { before: before[top], after: after[top] }]));
        if (field === null) close();
        say(field === null ? t("version.broughtBack", { when: i18n.dateTime(version.createdAt) }) : t("version.broughtField", { field: label ?? "" }), { label: t("version.undo"), run: () => undo(held) });
      })
      .catch((err: unknown) => {
        if (err instanceof DraftMoved || dryRunOutdated(err) || (isAroniaError(err) && (err.reason === "fieldConflict" || err.reason === "revisionMismatch"))) setMoved(true);
        else setProblem(err);
        void session.reread();
      })
      .finally(() => setBusy(false));
  };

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
    bringBack,
    busy: busy || read.isPlaceholderData,
    problem,
    moved,
    message,
    closeMessage: () => setMessage(null),
  };
}
