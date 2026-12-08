// The rich-text field's entry in the editor registry (builtins.ts): the TipTap editor is its own chunk, loaded the first
// time a form shows a rich-text field. Until it is there (or if it can't load), the field shows its text read-only, as
// the site renders it.
import { Component, lazy, Suspense, type ReactNode } from "react";
import { useI18n } from "../../i18n/i18n.js";
import { RichTextReadOnly } from "../fields.js";
import type { FieldEditorProps } from "../registry.js";

const RichTextEditor = lazy(() => import("./RichTextEditor.js"));

class LoadFailed extends Component<{ fallback: ReactNode; children: ReactNode }, { failed: boolean }> {
  override state = { failed: false };
  static getDerivedStateFromError() {
    return { failed: true };
  }
  override render() {
    return this.state.failed ? this.props.fallback : this.props.children;
  }
}

export function RichTextField(p: FieldEditorProps) {
  const { t } = useI18n();
  return (
    <LoadFailed fallback={<RichTextReadOnly {...p} note={t("editor.richText.failed")} />}>
      <Suspense fallback={<RichTextReadOnly {...p} note={t("editor.richText.loading")} />}>
        <RichTextEditor {...p} />
      </Suspense>
    </LoadFailed>
  );
}
