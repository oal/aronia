// What the assistant has for the person while its panel is out of sight (docs/spec/13-admin.md#the-assistant-m22): an
// answer, a question, or a turn that didn't finish. The frame marks the Assistant tab with it, and the bar's panel button
// while the panel is closed, and says it once.
import { useI18n } from "../i18n/i18n.js";
import type { AssistantWaits } from "./AssistantProvider.js";

const WORDS = { answered: "assistant.answered", question: "assistant.waits.question", unfinished: "assistant.waits.unfinished" } as const;

/** What waits, in a sentence, or null when nothing does. */
export function useWaitsWords(waits: AssistantWaits | null): string | null {
  const { t } = useI18n();
  return waits === null ? null : t(WORDS[waits]);
}

/** The mark itself; its sentence is the name of what it sits on. */
export function WaitsMark({ waits }: { waits: AssistantWaits }) {
  return (
    <span className="waits-mark" data-waits={waits} aria-hidden="true" data-testid="waits-mark">
      {waits === "question" ? "?" : waits === "unfinished" ? "!" : null}
    </span>
  );
}
