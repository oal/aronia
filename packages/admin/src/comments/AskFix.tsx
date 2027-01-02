// Handing comments to an agent (docs/spec/15-comments.md#agents): the assistant gets the prompt as a message in its conversation, and an
// agent elsewhere gets the same words by the clipboard. The prompt names the site and the comments, never their text: an agent reads
// that with its own rights.
import { useId, useState, type ReactNode } from "react";
import { useSite } from "../app.js";
import { useTurnContext } from "../assistant/AssistantPanel.js";
import { useAssistantIfAny, type AssistantApi } from "../assistant/AssistantProvider.js";
import { Icon } from "../components/icons.js";
import { Button, type ButtonProps } from "../components/ui.js";
import { useI18n } from "../i18n/i18n.js";
import { useComments } from "./CommentsProvider.js";
import { onlyInChangesets, type Comment } from "./model.js";

/** The prompt for these comments, in the person's language. */
export function useFixPrompt(): (comments: readonly Comment[]) => string {
  const { t, list } = useI18n();
  const { site, allSites, sites } = useSite();
  return (comments) => {
    const on = [...new Set(comments.flatMap((c) => c.entry.site ?? []))];
    const fallback = !allSites && site ? site : (sites[0]?.id ?? "-");
    const ask = t("comments.prompt", { count: comments.length, site: on.length > 0 ? list(on) : fallback, ids: comments.map((c) => c.id).join(", ") });
    return [ask, ...onlyInChangesets(comments).map(({ changeset, ids }) => t("comments.prompt.changeset", { count: ids.length, changeset, ids: ids.join(", ") }))].join("\n\n");
  };
}

/** The tab's assistant where this host has one and the person may use it, else null. */
export function useFixingAssistant(): AssistantApi | null {
  const assistant = useAssistantIfAny();
  return assistant?.available ? assistant : null;
}

type Look = Pick<ButtonProps, "variant" | "size" | "className">;

/** Asks the assistant to fix these, and shows its conversation. */
export function AskAssistant({ assistant, comments, label, ...look }: { assistant: AssistantApi; comments: readonly Comment[]; label: string } & Look) {
  const { t } = useI18n();
  const promptOf = useFixPrompt();
  const contextOf = useTurnContext();
  const waits = !assistant.running && assistant.conversation.pending !== null;
  return (
    <Button
      {...look}
      isDisabled={assistant.running || (!waits && comments.length === 0)}
      onPress={() => {
        // It asked the person something first: that is shown, and nothing is sent.
        if (!waits) void assistant.send(promptOf(comments), contextOf());
        assistant.setOpen(true);
      }}
      data-testid="comments-ask-assistant"
    >
      <Icon name="spark" className="agent-spark" />
      {assistant.running ? t("comments.assistantBusy") : waits ? t("comments.assistantWaits") : label}
    </Button>
  );
}

/** Copies the prompt; without the clipboard it shows the text to copy by hand. */
export function useCopyForAgent(): { copy: (comments: readonly Comment[]) => Promise<void>; byHand: ReactNode } {
  const { t } = useI18n();
  const id = useId();
  const promptOf = useFixPrompt();
  const say = useComments()?.say;
  const [shown, setShown] = useState<string | null>(null);
  const copy = async (comments: readonly Comment[]) => {
    const text = promptOf(comments);
    try {
      await navigator.clipboard.writeText(text);
      setShown(null);
      say?.(t("comments.copied"));
    } catch {
      setShown(text);
    }
  };
  const byHand =
    shown === null ? null : (
      <div className="field">
        <label className="field-label" htmlFor={id}>
          {t("comments.copyHere")}
        </label>
        <textarea id={id} className="input textarea" readOnly value={shown} rows={4} onFocus={(e) => e.currentTarget.select()} autoFocus />
      </div>
    );
  return { copy, byHand };
}
