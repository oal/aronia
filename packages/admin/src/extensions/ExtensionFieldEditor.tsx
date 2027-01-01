// Draws a field with an extension's editor (ADR 0047, docs/spec/13-admin.md#extensions). The extension is imported
// when the field is first shown, once for every field that uses it. While it loads, a box as high as the editor was last
// time keeps its place and nothing is typeable. On a wrong API version, a failed import, a missing editor export, a
// 10-second timeout or a render throw, the built-in editor takes over with the form's latest value and a line over it that
// says so, and stays for as long as the form is open.
import { Component, createContext, useCallback, useContext, useEffect, useLayoutEffect, useRef, type ComponentType, type ReactNode } from "react";
import type { JsonValue } from "@aronia-cms/client";
import type { AdminExtension, EditorProps } from "@aronia-cms/admin-extensions";
import type { FieldDef } from "../model/form.js";
import type { AdminExtensionConfig } from "../config.js";
import { Icon } from "../components/icons.js";
import { Loading } from "../components/Problem.js";
import { useI18n } from "../i18n/i18n.js";
import type { FieldEditor, FieldEditorProps } from "../editor/registry.js";
import { useForm } from "../editor/context.js";
import { ADMIN_EXTENSIONS_API_VERSION } from "./runtime.js";
import { heightOf, rememberHeight } from "./heights.js";
import { extensionLabelling, useExtension } from "./loader.js";

export interface ExtensionFieldEditorProps extends FieldEditorProps {
  config: AdminExtensionConfig;
  editorName: string;
  fallback: FieldEditor;
}

/** Tells the row whether the extension, rather than its built-in fallback, is drawing this field. */
export const ExtensionDrawnContext = createContext<((drawn: boolean) => void) | null>(null);

/** Reports whether this part draws the extension or the built-in fallback. */
function useReportExtensionDrawn(drawn: boolean): void {
  const report = useContext(ExtensionDrawnContext);
  useLayoutEffect(() => {
    report?.(drawn);
  }, [report, drawn]);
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

/**
 * The built-in editor, and over it a calm line for the person, who can't mend it: the reason is in the console. The row is
 * labelled for the extension's editor, so the built-in one brings the label it needs where the two differ.
 */
function ExtensionFallback(props: ExtensionFieldEditorProps): ReactNode {
  useReportExtensionDrawn(false);
  const { t } = useI18n();
  const { config, editorName, fallback, ...fieldProps } = props;
  const hintId = `${props.id}-extension-fallback`;
  const describedBy = [props.describedBy, hintId].filter(Boolean).join(" ");
  const Fallback = fallback.component;
  const own = fallback.labelling ?? "input";
  const row = extensionLabelling(config, editorName) ?? own;
  const editor = <Fallback {...fieldProps} describedBy={describedBy} />;
  return (
    <>
      <p className="extension-fallback" id={hintId} data-testid="extension-fallback">
        <Icon name="info" />
        <span>
          {t("form.extensionFallback")}
          {props.readOnly ? null : ` ${t("form.extensionFallback.saved")}`}
        </span>
      </p>
      {own === "input" && row === "group" ? (
        <label className="visually-hidden" htmlFor={props.id}>
          {props.label}
        </label>
      ) : null}
      {own === "group" && row === "input" ? (
        <div role="group" aria-label={props.label} aria-describedby={describedBy} className="field-group">
          {editor}
        </div>
      ) : (
        editor
      )}
    </>
  );
}

/** The editor's place while it loads: as high as it was last time with a value, or without one. */
function ExtensionLoading({ config, editorName, fallback, value }: ExtensionFieldEditorProps): ReactNode {
  useReportExtensionDrawn(false);
  const { t } = useI18n();
  const box = useRef<HTMLDivElement>(null);
  const height = heightOf(heightKey(config, editorName, value)) ?? ((fallback.labelling ?? "input") === "input" ? 40 : 160);
  useLayoutEffect(() => box.current?.style.setProperty("--extension-height", `${height}px`), [height]);
  return (
    <div className="extension-loading" ref={box} data-testid="extension-loading">
      <Loading label={t("common.loading")} />
    </div>
  );
}

function heightKey(config: AdminExtensionConfig, editorName: string, value: JsonValue | undefined): string {
  return `${config.name}/${editorName}${value === null || value === undefined ? ":empty" : ""}`;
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

/** Draws the extension's component and reports that it, not the fallback, is drawing the field. */
function DrawnExtension({ component: ExtensionComponent, props }: { component: ComponentType<EditorProps<JsonValue>>; props: EditorProps<JsonValue> }): ReactNode {
  useReportExtensionDrawn(true);
  return <ExtensionComponent {...props} />;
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
  const problems = ctx.problemsAt(fieldProps.path).map(({ path, warning }) => ({ path, code: warning.code, message: warning.message }));
  const onChange = useCallback((next: JsonValue) => {
    if (!mounted.current || readOnly.current) return;
    change.current(next);
  }, []);
  const onRenderError = useCallback(
    (error: unknown) => {
      console.error(`Admin extension '${config.name}' editor '${editorName}' failed to render.`, error);
    },
    [config.name, editorName],
  );
  const fallbackElement = <ExtensionFallback {...fieldProps} config={config} editorName={editorName} fallback={fallback} />;

  // Remembered for the next time it loads.
  const box = useRef<HTMLDivElement>(null);
  const key = heightKey(config, editorName, fieldProps.value);
  useEffect(() => {
    const element = box.current;
    if (element === null || typeof ResizeObserver === "undefined") return;
    const observer = new ResizeObserver(() => rememberHeight(key, element.offsetHeight));
    observer.observe(element);
    return () => observer.disconnect();
  }, [key]);

  const extensionProps: EditorProps<JsonValue> = {
    id: fieldProps.id,
    label: fieldProps.label,
    describedBy: fieldProps.describedBy,
    value: fieldProps.value ?? null,
    onChange,
    readOnly: fieldProps.readOnly,
    invalid: fieldProps.invalid || problems.length > 0,
    placeholder: fieldProps.placeholder ?? null,
    problems,
    field: { key: fieldProps.field.key, kind: fieldProps.field.kind, required: fieldProps.field.required },
  };
  return (
    <ExtensionRenderBoundary fallback={fallbackElement} onError={onRenderError}>
      <div className="extension-editor" ref={box}>
        <DrawnExtension component={ExtensionComponent} props={extensionProps} />
      </div>
    </ExtensionRenderBoundary>
  );
}

function LoadedExtensionFieldEditor(props: ExtensionFieldEditorProps): ReactNode {
  const state = useExtension(props.config);
  if (state.status === "loading") return <ExtensionLoading {...props} />;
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
