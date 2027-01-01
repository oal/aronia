// Draws a field with an extension's editor (ADR 0046, docs/spec/13-admin.md#extensions). The extension is imported
// when the field is first shown, once for every field that uses it. While it loads, the admin's loading indicator
// stands in the field's place and nothing is typeable. On a wrong API version, a failed import, a missing editor
// export, a 10-second timeout or a render throw, the built-in editor takes over with the form's latest value, says
// so under the field, and stays for as long as the form is open.
import { Component, useCallback, useEffect, useRef, useState, type ComponentType, type ReactNode } from "react";
import type { JsonValue } from "@aronia-cms/client";
import type { AdminExtension, EditorProps } from "@aronia-cms/admin-extensions";
import type { FieldDef } from "../model/form.js";
import type { AdminExtensionConfig } from "../config.js";
import { Loading } from "../components/Problem.js";
import { useI18n } from "../i18n/i18n.js";
import type { FieldEditor, FieldEditorProps } from "../editor/registry.js";
import { useForm } from "../editor/context.js";
import { ADMIN_EXTENSIONS_API_VERSION } from "./runtime.js";
import { extensionLabelling, useExtension } from "./loader.js";

export interface ExtensionFieldEditorProps extends FieldEditorProps {
  config: AdminExtensionConfig;
  editorName: string;
  fallback: FieldEditor;
}

const reported = new Set<string>();

function reportOnce(config: AdminExtensionConfig, editorName: string, reason: string): void {
  const key = `${config.name}\u001f${config.base}\u001f${config.script}\u001f${editorName}`;
  if (reported.has(key)) return;
  reported.add(key);
  console.error(`Admin extension '${config.name}' editor '${editorName}' cannot be used: ${reason}`);
}

/** For tests only: forget which fallbacks were already logged. */
export function resetExtensionReportsForTests(): void {
  reported.clear();
}

function staticReason(config: AdminExtensionConfig, editorName: string): string | null {
  if (config.api !== ADMIN_EXTENSIONS_API_VERSION) {
    return `it was built for API ${config.api}, and this admin provides API ${ADMIN_EXTENSIONS_API_VERSION}`;
  }
  if (!config.editors.includes(editorName)) return `it is not one of the extension's editors`;
  return null;
}

/** The built-in editor with a short hint saying why the field's own editor isn't used. */
function ExtensionFallback(props: ExtensionFieldEditorProps): ReactNode {
  const { t } = useI18n();
  const { config: _config, editorName: _editorName, fallback, ...fieldProps } = props;
  const hintId = `${props.id}-extension-fallback`;
  const describedBy = [props.describedBy, hintId].filter((id): id is string => typeof id === "string" && id.length > 0).join(" ") || undefined;
  const Fallback = fallback.component;
  return (
    <>
      <Fallback {...fieldProps} describedBy={describedBy} />
      <p className="field-hint extension-fallback" id={hintId} data-testid="extension-fallback">
        {t("form.extensionFallback")}
      </p>
    </>
  );
}

interface BoundaryProps {
  fallback: ReactNode;
  onError: (error: unknown) => void;
  children: ReactNode;
}

/** Keeps a throw in an extension's render (or effect) from reaching the rest of the admin. */
class ExtensionRenderBoundary extends Component<BoundaryProps, { failed: boolean }> {
  override state = { failed: false };

  static getDerivedStateFromError(): { failed: boolean } {
    return { failed: true };
  }

  override componentDidCatch(error: unknown): void {
    this.props.onError(error);
  }

  override render(): ReactNode {
    return this.state.failed ? this.props.fallback : this.props.children;
  }
}

function ExtensionEditorBody(props: ExtensionFieldEditorProps & { component: ComponentType<EditorProps<JsonValue>> }): ReactNode {
  const { config, editorName, fallback, component: ExtensionComponent, ...fieldProps } = props;
  const ctx = useForm();
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => {
      mounted.current = false;
    };
  }, []);
  const readOnly = useRef(fieldProps.readOnly);
  readOnly.current = fieldProps.readOnly;
  const change = useRef(fieldProps.onChange);
  change.current = fieldProps.onChange;
  const [renderFailed, setRenderFailed] = useState(false);

  const problems = ctx.problemsAt(fieldProps.path).map(({ path, warning }) => ({ path, code: warning.code, message: warning.message }));
  const onChange = useCallback((next: JsonValue) => {
    if (!mounted.current || readOnly.current) return;
    change.current(next);
  }, []);
  const onRenderError = useCallback(
    (error: unknown) => {
      console.error(`Admin extension '${config.name}' editor '${editorName}' failed to render.`, error);
      setRenderFailed(true);
    },
    [config.name, editorName],
  );
  const fallbackElement = <ExtensionFallback {...fieldProps} config={config} editorName={editorName} fallback={fallback} />;

  if (renderFailed) return fallbackElement;

  const extensionProps: EditorProps<JsonValue> = {
    id: fieldProps.id,
    label: fieldProps.label,
    describedBy: fieldProps.describedBy,
    value: fieldProps.value,
    onChange,
    readOnly: fieldProps.readOnly,
    invalid: fieldProps.invalid || problems.length > 0,
    placeholder: fieldProps.placeholder ?? null,
    problems,
    field: { key: fieldProps.field.key, kind: fieldProps.field.kind, required: fieldProps.field.required },
  };
  return (
    <ExtensionRenderBoundary fallback={fallbackElement} onError={onRenderError}>
      <ExtensionComponent {...extensionProps} />
    </ExtensionRenderBoundary>
  );
}

function LoadedExtensionFieldEditor(props: ExtensionFieldEditorProps): ReactNode {
  const { t } = useI18n();
  const state = useExtension(props.config);
  if (state.status === "loading") return <Loading label={t("common.loading")} />;
  if (state.status === "failed") return <ExtensionFallback {...props} />;
  const editor = state.module.editors?.[props.editorName];
  if (editor === undefined || typeof editor.component !== "function") {
    reportOnce(props.config, props.editorName, `it exports no editor named '${props.editorName}'`);
    return <ExtensionFallback {...props} />;
  }
  return <ExtensionEditorBody {...props} component={editor.component as unknown as ComponentType<EditorProps<JsonValue>>} />;
}

/** One field drawn by its named extension editor, with the built-in editor as its fallback. */
export function ExtensionFieldEditor(props: ExtensionFieldEditorProps): ReactNode {
  const reason = staticReason(props.config, props.editorName);
  if (reason !== null) {
    reportOnce(props.config, props.editorName, reason);
    return <ExtensionFallback {...props} />;
  }
  return <LoadedExtensionFieldEditor {...props} />;
}

const wrappers = new Map<string, FieldEditor>();

/**
 * The registry entry for a field that names an extension editor, or undefined when no extension of that name is
 * registered (the caller then keeps the built-in editor, silently). The entry is cached per extension, editor and
 * built-in kind so the component stays the same across renders.
 */
export function extensionEditorFor(
  field: Pick<FieldDef, "kind" | "format"> & { editor?: string | null | undefined },
  builtIn: FieldEditor | undefined,
  extensions: readonly AdminExtensionConfig[],
): FieldEditor | undefined {
  if (builtIn === undefined || !field.editor) return undefined;
  const slash = field.editor.indexOf("/");
  if (slash <= 0 || slash === field.editor.length - 1) return undefined;
  const extensionName = field.editor.slice(0, slash);
  const editorName = field.editor.slice(slash + 1);
  const config = extensions.find((extension) => extension.name === extensionName);
  if (config === undefined) return undefined;
  const key = [
    config.name, config.api, config.base, config.script, config.styles.join(","), config.editors.join(","),
    editorName, field.kind, field.format ?? "", builtIn.kind, builtIn.format ?? "",
  ].join("\u001f");
  const known = wrappers.get(key);
  if (known !== undefined) return known;
  function BoundExtensionEditor(props: FieldEditorProps): ReactNode {
    return <ExtensionFieldEditor {...props} config={config!} editorName={editorName} fallback={builtIn!} />;
  }
  const created: FieldEditor = {
    kind: field.kind,
    ...(field.format ? { format: field.format } : {}),
    get labelling() {
      return extensionLabelling(config!, editorName) ?? builtIn!.labelling ?? "input";
    },
    component: BoundExtensionEditor,
  };
  wrappers.set(key, created);
  return created;
}

/** For tests only: drop cached wrapper editors. */
export function resetExtensionEditorsForTests(): void {
  wrappers.clear();
}

// A module type import keeps the loaded shape in step with the public package.
export type { AdminExtension };
