// The React components for a form (docs/spec/14-forms.md#accessibility-and-appearance): unstyled and accessible
// markup for every built-in input, posting to /__aronia/form. The framework-free half of @aronia-cms/forms builds
// the form's context; this entry only draws it and starts the send-in-place script.

import { createElement, useEffect, useRef, useState, type ComponentType, type ReactNode } from "react";
import { toHtml, type RichText as RichTextValue } from "@aronia-cms/richtext";
import {
  createFormContext,
  FORM_ENDPOINT,
  HONEYPOT_ATTRIBUTES,
  summaryItemText,
  type FieldAttributes,
  type FormContext as FormDataContext,
  type FormField,
  type FormOptions,
  type FormState,
} from "./context.js";
import { normalizeInstance } from "./cookie.js";
import type { FormMessages, FormMessagesInput } from "./messages.js";
import { INPUT_TYPES, isRichText, type FormEntry, type FormInput } from "./types.js";
import { enhanceForms } from "./send.js";

export type { FormEntry, FormField, FormInput, FormMessages, FormMessagesInput, FormState };
export type { FormDataContext };

/** What a site's own markup of the whole form gets: the form's context, with the honeypot ready to render. */
export type ReactFormContext = Omit<FormDataContext, "honeypot"> & { honeypot: ReactNode };
/** The context a React form's `children` gets. */
export type FormContext = ReactFormContext;

/** What a site's own component for one input gets. */
export interface FormInputComponentProps {
  field: FormField;
  context: FormDataContext;
}

/** Views that replace the markup of one input, by type: `{ formEmailInput: MyEmailInput }`. */
export type FormInputComponents = Readonly<Record<string, ComponentType<FormInputComponentProps> | null | undefined>>;

export interface FormProps {
  /**
   * The form entry, or a reference stub or null. A form that isn't live (a stub without fields, a draft, null) draws
   * nothing.
   */
  value?: FormEntry | null;
  /** The language of the form and the visitor's messages. Default: the form entry's locale. */
  locale?: string;
  /** The form's page, the path a plain post goes back to. Default `/`. */
  page?: string;
  /** Which copy of the form on the page: `0` (default), `1`, ... */
  instance?: string | number;
  /** Whether the form is drawn in a preview: it says so and sending checks everything, storing nothing. */
  preview?: boolean;
  /**
   * Kept answers, problems, notice or sent message (a plain post's page, or the page after a 303). Only that page's
   * first render has it, so a later `null` for the same form and page keeps the one before.
   */
  state?: FormState | null;
  /** Extra messages by locale, or a function giving the messages for a locale. */
  messages?: FormMessagesInput | ((locale: string) => FormMessages);
  /** The address a form posts to. Default `/__aronia/form`. */
  endpoint?: string;
  /** An extra class on the wrapper around the form. */
  className?: string;
  /** Replaces the markup of one input, by its type. */
  components?: FormInputComponents;
  /**
   * Replaces the whole form: a node, or a function of the form's context (ids, names, hidden fields, honeypot,
   * answers, problems and state). With `formAttributes`, `hiddenFields` and the `data-aronia-form` attribute the
   * shared script sends it too.
   */
  children?: ReactNode | ((context: ReactFormContext) => ReactNode);
  /** Draws a rich text input's text. Default: the rich text's HTML, from `@aronia-cms/richtext`. */
  renderRichText?: (text: unknown) => ReactNode;
}

const inputTypes = new Set<string>(Object.values(INPUT_TYPES));
/** How many mounted forms hold each `<formId>:<instance>`, to warn about two copies sharing an instance in development. */
const mountedForms = new Map<string, number>();
const warnedForms = new Set<string>();

declare const process: { env: { NODE_ENV?: string } };

/** Whether this is a development build (Vite's DEV, else NODE_ENV; false where neither can tell). */
function inDevelopment(): boolean {
  const env = (import.meta as { env?: { DEV?: unknown } }).env;
  if (typeof env?.DEV === "boolean") return env.DEV;
  try {
    return process.env.NODE_ENV === "development";
  } catch {
    return false;
  }
}

/** The label of a control, with the required text beside it when it is required. */
function Label({ field, ariaHidden }: { field: FormField; ariaHidden: boolean }): ReactNode {
  return (
    <>
      {field.required ? `${field.label} ` : field.label}
      {field.required ? (
        <span className="aronia-form-required" {...(ariaHidden ? { "aria-hidden": "true" } : {})}>
          {field.requiredText}
        </span>
      ) : null}
    </>
  );
}

/** The help text, when the input has one. */
function Help({ field }: { field: FormField }): ReactNode {
  return field.helpText === null || field.helpId === null ? null : (
    <p id={field.helpId} className="aronia-form-help">
      {field.helpText}
    </p>
  );
}

function ariaOf(field: FormField): { "aria-invalid"?: "true"; "aria-describedby"?: string } {
  return {
    ...(field.error !== null ? { "aria-invalid": "true" as const } : {}),
    ...(field.describedBy !== null ? { "aria-describedby": field.describedBy } : {}),
  };
}

function defaultRichText(text: unknown): ReactNode {
  if (text === null || text === undefined || typeof text !== "object") return null;
  const doc = text as { type?: unknown; content?: unknown };
  if (doc.type !== "doc" || !Array.isArray(doc.content)) return null;
  const html = toHtml(text as RichTextValue);
  return html.length === 0 ? null : <div dangerouslySetInnerHTML={{ __html: html }} />;
}

/** One input's control, built in or the site's own. */
function InputControl({ field, context, components, renderRichText }: {
  field: FormField;
  context: FormDataContext;
  components: FormInputComponents;
  renderRichText: (text: unknown) => ReactNode;
}): ReactNode {
  const custom = components[field.input.type];
  if (typeof custom === "function") return createElement(custom, { field, context });
  const fields = field.input.fields;
  const type = field.input.type;
  if (!inputTypes.has(type)) return null;
  if (type === INPUT_TYPES.richText) {
    return <div className="aronia-form-text">{renderRichText(fields.text)}</div>;
  }
  if (type === INPUT_TYPES.checkbox) {
    const invalid = field.error !== null ? "true" : field.required ? "false" : undefined;
    return (
      <>
        <div className="aronia-form-choice">
          <input
            type="checkbox"
            id={field.id}
            name={field.name}
            value="true"
            defaultChecked={field.checked}
            required={field.required}
            {...(invalid !== undefined ? { "aria-invalid": invalid } : {})}
            {...(field.describedBy !== null ? { "aria-describedby": field.describedBy } : {})}
          />
          <label htmlFor={field.id}>
            <Label field={field} ariaHidden />
          </label>
        </div>
        <Help field={field} />
      </>
    );
  }
  if (type === INPUT_TYPES.choice) {
    return (
      <fieldset
        id={`${field.id}-group`}
        className="aronia-form-choices"
        role="radiogroup"
        {...(field.required ? { "aria-required": "true" } : {})}
        {...ariaOf(field)}
      >
        <legend>
          <Label field={field} ariaHidden />
        </legend>
        <Help field={field} />
        {field.options.map((option) => (
          <div className="aronia-form-choice" key={option.key}>
            <input type="radio" id={option.id} name={field.name} value={option.key}
              defaultChecked={field.values.length === 1 && (field.values[0] ?? "").trim() === option.key} />
            <label htmlFor={option.id}>{option.label}</label>
          </div>
        ))}
      </fieldset>
    );
  }
  if (type === INPUT_TYPES.multipleChoice) {
    return (
      <fieldset id={`${field.id}-group`} className="aronia-form-choices" {...ariaOf(field)}>
        <legend>
          <Label field={field} ariaHidden={false} />
        </legend>
        <Help field={field} />
        {field.options.map((option) => (
          <div className="aronia-form-choice" key={option.key}>
            <input type="checkbox" id={option.id} name={field.name} value={option.key}
              defaultChecked={field.values.some((value) => value.trim() === option.key)} />
            <label htmlFor={option.id}>{option.label}</label>
          </div>
        ))}
      </fieldset>
    );
  }
  const label = (
    <label htmlFor={field.id}>
      <Label field={field} ariaHidden />
    </label>
  );
  const common = {
    id: field.id,
    name: field.name,
    required: field.required,
    ...ariaOf(field),
  };
  if (type === INPUT_TYPES.longText) {
    return (
      <>
        {label}
        <Help field={field} />
        <textarea
          {...common}
          rows={5}
          defaultValue={field.text}
          {...(field.autocomplete !== null ? { autoComplete: field.autocomplete } : {})}
          {...(fields.minLength !== null && fields.minLength !== undefined ? { minLength: fields.minLength } : {})}
          {...(fields.maxLength !== null && fields.maxLength !== undefined ? { maxLength: fields.maxLength } : {})}
        />
      </>
    );
  }
  if (type === INPUT_TYPES.email) {
    return (
      <>
        {label}
        <Help field={field} />
        <input {...common} type="email" defaultValue={field.text} autoComplete="email" inputMode="email" maxLength={254} />
      </>
    );
  }
  if (type === INPUT_TYPES.phone) {
    return (
      <>
        {label}
        <Help field={field} />
        <input {...common} type="tel" defaultValue={field.text} autoComplete="tel" inputMode="tel" maxLength={32} />
      </>
    );
  }
  if (type === INPUT_TYPES.number) {
    return (
      <>
        {label}
        <Help field={field} />
        <input
          {...common}
          type="number"
          defaultValue={field.text}
          inputMode="decimal"
          step="any"
          {...(field.autocomplete !== null ? { autoComplete: field.autocomplete } : {})}
          {...(fields.min !== null && fields.min !== undefined ? { min: fields.min } : {})}
          {...(fields.max !== null && fields.max !== undefined ? { max: fields.max } : {})}
        />
      </>
    );
  }
  if (type === INPUT_TYPES.date) {
    return (
      <>
        {label}
        <Help field={field} />
        <input
          {...common}
          type="date"
          defaultValue={field.text}
          {...(field.autocomplete !== null ? { autoComplete: field.autocomplete } : {})}
          {...(fields.min !== null && fields.min !== undefined ? { min: String(fields.min) } : {})}
          {...(fields.max !== null && fields.max !== undefined ? { max: String(fields.max) } : {})}
        />
      </>
    );
  }
  // formShortTextInput, and the default for any type marked built in above
  return (
    <>
      {label}
      <Help field={field} />
      <input
        {...common}
        type="text"
        defaultValue={field.text}
        {...(field.autocomplete !== null ? { autoComplete: field.autocomplete } : {})}
        {...(fields.minLength !== null && fields.minLength !== undefined ? { minLength: fields.minLength } : {})}
        {...(fields.maxLength !== null && fields.maxLength !== undefined ? { maxLength: fields.maxLength } : {})}
      />
    </>
  );
}

/** The hidden honeypot: out of the way of screen readers, keyboards and password managers. */
function Honeypot(): ReactNode {
  return (
    <div {...HONEYPOT_ATTRIBUTES.wrapper}>
      <input {...HONEYPOT_ATTRIBUTES.input} />
    </div>
  );
}

/** One input's wrapper: the attributes the script finds its controls by, then the control and its error text. */
function FormFieldView({ field, context, components, renderRichText }: {
  field: FormField;
  context: FormDataContext;
  components: FormInputComponents;
  renderRichText: (text: unknown) => ReactNode;
}): ReactNode {
  const attributes: FieldAttributes = context.fieldAttributes(field.key);
  return (
    <div className={isRichText(field.input) ? "aronia-form-field aronia-form-text" : "aronia-form-field"} {...attributes}>
      <InputControl field={field} context={context} components={components} renderRichText={renderRichText} />
      {!isRichText(field.input) && field.error !== null ? (
        <p id={field.errorId} className="aronia-form-error" data-aronia-error={field.key}>
          {field.error}
        </p>
      ) : null}
    </div>
  );
}

/** The summary of problems: before the inputs, linking each error to its control. */
function ErrorSummary({ context }: { context: FormDataContext }): ReactNode {
  return (
    <div id={context.summaryId} className="aronia-form-errors" role="alert" tabIndex={-1} autoFocus>
      <p>{context.errorSummaryText}</p>
      <ul>
        {context.problems.map((problem) => (
          <li key={problem.key}>
            <a href={`#${problem.inputId}`}>{summaryItemText(problem.label, problem.message)}</a>
          </li>
        ))}
      </ul>
    </div>
  );
}

/**
 * Draws a form from its entry: `value` is the form read whole (a stub, a draft or null draws nothing). Each input is
 * unstyled and accessible; `components` replaces the markup of one input's type and `children` the whole form. On the
 * browser the shared script sends the form in place; without JavaScript the plain post still works.
 */
export function Form(props: FormProps): ReactNode {
  // Another form, copy, page or language starts anew: the script may have changed or replaced the form's elements.
  const { value, instance, page, locale } = props;
  return <DrawnForm key={JSON.stringify([value?.id, normalizeInstance(instance), page, locale ?? value?.locale])} {...props} />;
}

function DrawnForm({
  value,
  locale,
  page,
  instance,
  preview,
  state: givenState,
  messages,
  endpoint,
  className,
  components = {},
  children,
  renderRichText = defaultRichText,
}: FormProps): ReactNode {
  const rootRef = useRef<HTMLDivElement>(null);
  // The post's state is only in the page the server drew: loaders that run again in the browser (a preview's edit,
  // `router.invalidate()`) have none, and the answers, the errors and the message stay.
  const [keptState, setKeptState] = useState(givenState ?? null);
  if (givenState && givenState !== keptState) setKeptState(givenState);
  const state = givenState ?? keptState;
  useEffect(() => {
    enhanceForms();
  }, []);
  const formOptions: FormOptions = {
    ...(locale !== undefined ? { locale } : {}),
    ...(page !== undefined ? { page } : {}),
    ...(instance !== undefined ? { instance } : {}),
    ...(preview !== undefined ? { preview } : {}),
    state,
    ...(messages !== undefined ? { messages } : {}),
    ...(endpoint !== undefined ? { endpoint } : {}),
  };
  const context = createFormContext(value ?? null, formOptions);
  const contextKey = context === null ? null : `${context.formId}:${context.instance}`;
  // What the script removes or replaces: a change here draws the root anew, since React can't change elements that are gone.
  const stateKey = context === null
    ? ""
    : JSON.stringify([context.preview, context.sent, context.sentMessage, context.notice, context.problems.map(({ key, message }) => [key, message])]);
  // In development, two mounted copies of the same form with the same instance warn once: their ids and answers
  // would collide. A counter while rendering isn't safe in React, so the site gives each copy its instance.
  useEffect(() => {
    if (contextKey === null || !inDevelopment()) return;
    const count = (mountedForms.get(contextKey) ?? 0) + 1;
    mountedForms.set(contextKey, count);
    if (count === 2 && !warnedForms.has(contextKey)) {
      warnedForms.add(contextKey);
      const [formId = "", instance = "0"] = contextKey.split(":");
      const { console } = globalThis as { console?: { warn(...data: unknown[]): void } };
      console?.warn(
        `Aronia: two forms with the id "${formId}" and the instance "${instance}" are mounted on this page. ` +
          "Set a different instance prop on each copy (0, 1, ...) so their ids and answers stay apart.",
      );
    }
    return () => {
      const left = (mountedForms.get(contextKey) ?? 1) - 1;
      if (left <= 0) mountedForms.delete(contextKey);
      else mountedForms.set(contextKey, left);
    };
  }, [contextKey]);
  // The summary, notice or sent message takes focus (its markup is on the server with autofocus; this covers a
  // client render too). The send-in-place script focuses what it adds itself.
  useEffect(() => {
    rootRef.current?.querySelector<HTMLElement>(".aronia-form-errors, .aronia-form-notice, .aronia-form-sent")?.focus();
  }, [stateKey]);
  if (context === null) return null;
  const wrapper = ["aronia-form", className].filter((part): part is string => typeof part === "string" && part.length > 0).join(" ");
  return (
    <div key={stateKey} className={wrapper} ref={rootRef}>
      {context.preview ? (
        <p className="aronia-form-preview" role="note">
          {context.previewText}
        </p>
      ) : null}
      {children !== undefined ? (
        typeof children === "function" ? children({ ...context, honeypot: <Honeypot /> }) : children
      ) : context.sent ? (
        <p className="aronia-form-sent" role="status" tabIndex={-1} autoFocus>
          {context.sentMessage}
        </p>
      ) : (
        <form {...context.formAttributes}>
          {context.hiddenFields.map((hidden) => (
            <input key={hidden.name} type="hidden" name={hidden.name} value={hidden.value} />
          ))}
          <Honeypot />
          {context.notice ? (
            <p className="aronia-form-notice" role="alert" tabIndex={-1} autoFocus>
              {context.tryAgainText}
            </p>
          ) : null}
          {context.problems.length > 0 ? <ErrorSummary context={context} /> : null}
          {context.fields.map((field) => (
            <FormFieldView key={field.key} field={field} context={context} components={components} renderRichText={renderRichText} />
          ))}
          <button type="submit">{context.submitText}</button>
        </form>
      )}
    </div>
  );
}

export { FORM_ENDPOINT, createFormContext, enhanceForms };
