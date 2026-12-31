// Entries that exist only as a shared draft, seen from a changeset (docs/spec/13-admin.md#where-edits-go): a changeset's
// view lists an entry never published that the changeset holds no draft of from its shared draft, marked
// `layer: "shared"` by the core. The admin shows the mark ("Shared draft only") and offers Add to changeset, which forks
// the shared draft into the changeset (changesets.addEntry from shared). Whether it may is the core's answer.
import { useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { useApp } from "../app.js";
import { useI18n } from "../i18n/i18n.js";
import { ProblemNotice } from "./Problem.js";
import { Notice } from "./ui.js";
import { matchedWarningTexts } from "../editor/matchedWarnings.js";
import { refreshAfterChange } from "./refresh.js";
import { Button } from "./ui.js";

/** What the core marks a summary read from the shared draft with. */
export const SHARED_LAYER = "shared";

/** Whether a summary in a changeset's view was read from the shared draft. */
export function sharedOnly(item: { layer?: string | null | undefined }, changeset: string | null): boolean {
  return changeset !== null && item.layer === SHARED_LAYER;
}

export function SharedOnlyChip() {
  const { t } = useI18n();
  return (
    <span className="chip chip-shared" title={t("shared.onlyText")} data-testid="shared-only">
      {t("shared.only")}
    </span>
  );
}

/** Adds an entry's shared draft to a changeset and refreshes every list that shows it. */
export function useAddToChangeset(changeset: string | null) {
  const { t, languageName, list } = useI18n();
  const { api } = useApp();
  const client = useQueryClient();
  const [pending, setPending] = useState<string | null>(null);
  const [error, setError] = useState<{ entry: string; error: unknown } | null>(null);
  const [warnings, setWarnings] = useState<readonly string[]>([]);
  const add = async (entry: string): Promise<boolean> => {
    if (changeset === null) return false;
    setPending(entry);
    setError(null);
    setWarnings([]);
    try {
      const result = await api.call("changesets.addEntry", { changeset, entry, from: "shared" });
      await refreshAfterChange(client, changeset);
      setWarnings(matchedWarningTexts(result.warnings, { t, languageName, list }));
      return true;
    } catch (err) {
      setError({ entry, error: err });
      return false;
    } finally {
      setPending(null);
    }
  };
  return { add, pending, error, warnings, clear: () => setError(null) };
}

/** "Add to changeset" for one entry, with the refusal under it when there is one. */
export function AddToChangesetButton({ entry, changeset, onAdded, title }: { entry: string; changeset: string; onAdded?: () => void; title: string }) {
  const { t } = useI18n();
  const { add, pending, error, warnings } = useAddToChangeset(changeset);
  return (
    <>
      <Button
        size="sm"
        icon="plus"
        className="cell-action"
        {...(pending ? {} : { "aria-label": t("shared.addNamed", { title }) })}
        isDisabled={pending !== null}
        data-testid="add-to-changeset"
        onPress={() => {
          void add(entry).then((ok) => {
            if (ok) onAdded?.();
          });
        }}
      >
        {pending ? t("shared.adding") : t("shared.add")}
      </Button>
      {error ? <ProblemNotice error={error.error} /> : null}
      {warnings.length > 0 ? (
        <Notice tone="warning" title={t("changeset.warning.title")} testId="add-to-changeset-warnings">
          {warnings.map((text) => (
            <p key={text}>{text}</p>
          ))}
        </Notice>
      ) : null}
    </>
  );
}
