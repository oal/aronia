// The data of a drawn form (docs/spec/14-forms.md#accessibility-and-appearance): ids, names, kept answers,
// problems in the form's order, hidden fields and the attributes the script reads. It is framework-free, so React,
// Astro and any other front end read the same shape.

import { normalizeInstance } from "./cookie.js";
import { ENGLISH_MESSAGES, formatMessage, messagesFor, type FormMessages, type FormMessagesInput } from "./messages.js";
import { isCheckbox, isChoice, isMultipleChoice, isRichText, optionsOf, type FormEntry, type FormInput, type FormInputFields } from "./types.js";

/** Where a form's address lives on every front end. */
export const FORM_ENDPOINT = "/__aronia/form";

/** The answers a form was sent with, by input key, as one text or a list. */
export type FormAnswers = Readonly<Record<string, string | readonly string[] | null | undefined>>;

/** A form's state: what was posted, or what the sent page shows. */
export interface FormState {
  /**
   * Which copy of the form on the page this state is for: `0`, `1`, ... A Form for another instance ignores the
   * state, so two copies given the same state put the answers and problems on the posted one only. Absent applies to
   * the form it is given to.
   */
  instance?: string | number | null;
  answers?: FormAnswers | null;
  problems?: Readonly<Record<string, string>> | null;
  /** Asks the visitor to try again (too many, or the CMS didn't answer). */
  notice?: boolean;
  /** Whether the sent message is shown (the page after a 303 with the cookie and the form's query parameter). */
  sent?: boolean;
  /** The message after sending; the form's own when absent. */
  sentMessage?: string | null;
}

/** What the `/__aronia/form` handler keeps for the page drawn again after a plain post. */
export interface FormPost {
  formId: string;
  instance: string;
  page: string;
  locale: string;
  answers: Record<string, string[]>;
  problems: Record<string, string>;
  notice: boolean;
}

export interface FormOptions {
  /** The language of the form and the visitor's messages. Default: the form entry's locale. */
  locale?: string;
  /** The form's page, the path a plain post goes back to. Default: `/`. */
  page?: string;
  /** Which copy of the form on the page: `0` (default), `1`, ... at most `999`. */
  instance?: string | number;
  preview?: boolean;
  state?: FormState | null;
  /** Extra messages by locale, or a function giving the messages for a locale. */
  messages?: FormMessagesInput | ((locale: string) => FormMessages);
  /** The address a form posts to. Default `/__aronia/form`. */
  endpoint?: string;
}

/** One problem of a form, in the form's order, with the input's label and ids. */
export interface FormProblem {
  key: string;
  label: string;
  message: string;
  inputId: string;
  errorId: string;
}

/** The attributes of the `<form>` element. */
export interface FormAttributes {
  method: "post";
  action: string;
  className: string;
  noValidate: true;
  "data-aronia-form": string;
  "data-aronia-endpoint": string;
  "data-aronia-try-again": string;
  "data-aronia-cannot-send": string;
  "data-aronia-summary": string;
  "data-aronia-summary-id": string;
}

/** The attributes of an input's wrapper, which the script uses to find that input's controls, label and error. */
export interface FieldAttributes {
  "data-aronia-input": string;
  "data-aronia-label": string;
  "data-aronia-error-id": string;
}

/** What a site's own markup for one input gets: ids, names, answer, error, options and the ARIA values. */
export interface FormField {
  input: FormInput;
  key: string;
  index: number;
  /** The id of the input's first control. */
  id: string;
  /** The name the control posts under: `answers[<key>]`. */
  name: string;
  label: string;
  helpText: string | null;
  helpId: string | null;
  required: boolean;
  /** The text after a required label, from FormMessages. */
  requiredText: string;
  error: string | null;
  errorId: string;
  /** `aria-describedby`'s value: the help text and the error text, when present; null when there are neither. */
  describedBy: string | null;
  /** The posted answer's values, in order. */
  values: string[];
  /** The answer when it is exactly one text, else "". */
  text: string;
  /** Whether a checkbox answer is ticked. */
  checked: boolean;
  /** `aria-invalid`: "true" on an error, null otherwise (a required checkbox's own is decided by its view). */
  invalid: "true" | null;
  autocomplete: string | null;
  options: { key: string; label: string; id: string }[];
}

/** The hidden honeypot's attributes: out of the way of screen readers, keyboards and password managers. */
export interface HoneypotAttributes {
  wrapper: { className: string; hidden: true; "aria-hidden": "true" };
  input: { type: "text"; name: "hidden"; tabIndex: -1; autoComplete: "off"; "aria-hidden": "true" };
}

export const HONEYPOT_ATTRIBUTES: HoneypotAttributes = {
  wrapper: { className: "aronia-form-protection", hidden: true, "aria-hidden": "true" },
  input: { type: "text", name: "hidden", tabIndex: -1, autoComplete: "off", "aria-hidden": "true" },
};

/**
 * The text of a problem in the error summary: the input's label and the problem's message. A label that already
 * ends in `.`, `?`, `!`, `:` or `…` keeps its punctuation and the space, with no colon; an empty label leaves only
 * the message. The cases are in tests/fixtures/forms/summary.json.
 */
export function summaryItemText(label: string | null | undefined, message: string): string {
  const text = (label ?? "").trimEnd();
  if (text.length === 0) return message;
  return /[.?!:…]$/.test(text) ? `${text} ${message}` : `${text}: ${message}`;
}

/** One form drawn, with every id and text its markup reads. */
export interface FormContext {
  form: FormEntry;
  formId: string;
  instance: string;
  locale: string;
  page: string;
  preview: boolean;
  sent: boolean;
  sentMessage: string | null;
  notice: boolean;
  messages: FormMessages;
  previewText: string;
  errorSummaryText: string;
  tryAgainText: string;
  cannotSendText: string;
  requiredText: string;
  submitText: string;
  endpoint: string;
  inputs: FormInput[];
  fields: FormField[];
  problems: FormProblem[];
  answers: Record<string, string[]>;
  hiddenFields: { name: string; value: string }[];
  formAttributes: FormAttributes;
  /** The hidden honeypot, for a site's own markup of the whole form. */
  honeypot: HoneypotAttributes;
  summaryId: string;
  labelOf(key: string | null | undefined): string;
  idOf(key: string | null | undefined): string;
  errorIdOf(key: string | null | undefined): string;
  helpIdOf(key: string | null | undefined): string;
  nameOf(key: string | null | undefined): string;
  answerOf(key: string | null | undefined): string[];
  problemOf(key: string | null | undefined): string | null;
  fieldAttributes(key: string | null | undefined): FieldAttributes;
  fieldOf(key: string | null | undefined): FormField | null;
}

const EMPTY: string[] = [];

function isFormInput(value: unknown): value is FormInput {
  if (value === null || typeof value !== "object") return false;
  const input = value as { key?: unknown; type?: unknown; fields?: unknown };
  return typeof input.key === "string" && typeof input.type === "string" && input.fields !== null && typeof input.fields === "object";
}

function fieldsOf(input: FormInput): FormInputFields {
  return input.fields;
}

/** Normalizes an answer value into its list of texts. */
export function answerValues(answer: string | readonly string[] | null | undefined): string[] {
  if (answer === null || answer === undefined) return EMPTY;
  return typeof answer === "string" ? [answer] : [...answer];
}

/** Whether a checkbox answer is ticked: true for `true` or `on`, false for nothing, a blank text or `false`. */
export function answerChecked(values: readonly string[]): boolean {
  if (values.length !== 1) return false;
  const value = values[0] ?? "";
  if (value.trim().length === 0 || value === "false") return false;
  return value === "true" || value === "on";
}

/** The browser's autocomplete hint for an input, from its type and its name for integrations (never `off`). */
export function autocompleteFor(type: string, name: string | null | undefined): string | null {
  if (type === "formEmailInput") return "email";
  if (type === "formPhoneInput") return "tel";
  switch ((name ?? "").trim().toLowerCase()) {
    case "name":
    case "fullname":
      return "name";
    case "email":
      return "email";
    case "phone":
    case "tel":
    case "telephone":
      return "tel";
    case "organization":
    case "organisation":
    case "company":
      return "organization";
    case "address":
    case "street":
      return "street-address";
    case "postalcode":
    case "postcode":
    case "zip":
      return "postal-code";
    case "city":
    case "town":
      return "address-level2";
    case "country":
      return "country-name";
    case "url":
    case "website":
      return "url";
    default:
      return null;
  }
}

/** The id of the form's summary of problems. */
export function summaryIdOf(formId: string, instance: string | number = 0): string {
  return `aronia-form-${formId.replaceAll("-", "").toLowerCase()}-${normalizeInstance(instance)}-errors`;
}

/** The id of an input's first control: `aronia-form-<formId>-<instance>-<index>`. */
export function inputIdOf(formId: string, instance: string | number, index: number): string {
  return `aronia-form-${formId.replaceAll("-", "").toLowerCase()}-${normalizeInstance(instance)}-${index}`;
}

/**
 * Builds what drawing and sending a form need, or null when the value isn't a form read whole and live (a
 * reference stub, a draft, null): a form that isn't live draws nothing.
 */
export function createFormContext(form: FormEntry | null | undefined, options: FormOptions = {}): FormContext | null {
  if (form === null || form === undefined || typeof form !== "object") return null;
  const status = form.sys?.status;
  if (status !== undefined && status !== "published") return null;
  const fields = form.fields;
  if (fields === null || fields === undefined || typeof fields !== "object" || !Array.isArray(fields.inputs)) return null;

  const locale = options.locale ?? form.locale ?? "en";
  const page = options.page ?? "/";
  const instance = normalizeInstance(options.instance ?? 0);
  const preview = options.preview === true;
  const givenState = options.state ?? null;
  const stateInstance = givenState?.instance !== undefined && givenState?.instance !== null
    ? normalizeInstance(givenState.instance)
    : null;
  // A state that names another copy of the form is not this copy's: answers and problems stay on the posted one.
  const state = givenState !== null && (stateInstance === null || stateInstance === instance) ? givenState : null;
  const messages = typeof options.messages === "function"
    ? options.messages(locale)
    : messagesFor(locale, options.messages);
  const endpoint = options.endpoint ?? FORM_ENDPOINT;

  const inputs = fields.inputs.filter(isFormInput);
  // Without a prototype, so keys such as __proto__, constructor and toString are ordinary answer keys.
  const answers: Record<string, string[]> = Object.create(null) as Record<string, string[]>;
  for (const [key, value] of Object.entries(state?.answers ?? {})) answers[key] = answerValues(value);
  const givenProblems: Record<string, string> = Object.create(null) as Record<string, string>;
  for (const [key, value] of Object.entries(state?.problems ?? {})) givenProblems[key] = value;

  const ids = new Map<string, string>();
  const labels = new Map<string, string>();
  const used = new Set<string>();
  const ordered: FormProblem[] = [];
  const fieldsList: FormField[] = [];

  inputs.forEach((input, index) => {
    const key = input.key;
    const inputFields = fieldsOf(input);
    const label = typeof inputFields.label === "string" ? inputFields.label : "";
    const id = inputIdOf(form.id, instance, index);
    if (!ids.has(key)) ids.set(key, id);
    if (!labels.has(key)) labels.set(key, label);
    const error = Object.hasOwn(givenProblems, key) ? (givenProblems[key] ?? "") : null;
    if (error !== null && error.length > 0) {
      ordered.push({ key, label, message: error, inputId: id, errorId: `${id}-error` });
    }
    const values = Object.hasOwn(answers, key) ? answers[key]! : EMPTY;
    const helpText = typeof inputFields.helpText === "string" && inputFields.helpText.length > 0 ? inputFields.helpText : null;
    const helpId = helpText === null ? null : `${id}-help`;
    const errorId = `${id}-error`;
    const describedBy = [helpId, error !== null && error.length > 0 ? errorId : null].filter((part): part is string => part !== null).join(" ") || null;
    const options = isChoice(input) || isMultipleChoice(input)
      ? optionsOf(input).map((option, i) => ({ ...option, id: i === 0 ? id : `${id}-${i}` }))
      : [];
    used.add(key);
    fieldsList.push({
      input,
      key,
      index,
      id,
      name: `answers[${key}]`,
      label,
      helpText,
      helpId,
      required: inputFields.required === true,
      requiredText: messages.requiredIndicator,
      error: error !== null && error.length > 0 ? error : null,
      errorId,
      describedBy,
      values,
      text: values.length === 1 ? (values[0] ?? "") : "",
      checked: isCheckbox(input) && answerChecked(values),
      invalid: error !== null && error.length > 0 ? "true" : null,
      autocomplete: autocompleteFor(input.type, typeof inputFields.name === "string" ? inputFields.name : null),
      options,
    });
  });

  // A problem whose input isn't in the form is listed too, with its message and no target.
  for (const [key, message] of Object.entries(givenProblems)) {
    if (used.has(key) || message.length === 0) continue;
    ordered.push({ key, label: "", message, inputId: "", errorId: "" });
  }

  const formId = form.id;
  const summaryId = summaryIdOf(formId, instance);
  const submitText = fields.submitText ?? "";
  const successMessage = typeof fields.successMessage === "string" && fields.successMessage.trim().length > 0 ? fields.successMessage : null;
  const sent = state?.sent === true;
  const sentMessage = sent ? (state?.sentMessage ?? successMessage ?? messages.sent) : null;

  const labelOf = (key: string | null | undefined): string => labels.get(key ?? "") ?? "";
  const fallbackId = `aronia-form-${formId.replaceAll("-", "").toLowerCase()}-${instance}-input`;
  const idOf = (key: string | null | undefined): string => ids.get(key ?? "") ?? fallbackId;
  const errorIdOf = (key: string | null | undefined): string => `${idOf(key)}-error`;
  const helpIdOf = (key: string | null | undefined): string => `${idOf(key)}-help`;
  const nameOf = (key: string | null | undefined): string => `answers[${key ?? ""}]`;
  const answerOf = (key: string | null | undefined): string[] => {
    const name = key ?? "";
    return Object.hasOwn(answers, name) ? answers[name]! : EMPTY;
  };
  const problemOf = (key: string | null | undefined): string | null => {
    const name = key ?? "";
    return Object.hasOwn(givenProblems, name) && givenProblems[name]!.length > 0 ? givenProblems[name]! : null;
  };

  return {
    form,
    formId,
    instance,
    locale,
    page,
    preview,
    sent,
    sentMessage,
    notice: state?.notice === true,
    messages,
    previewText: messages.preview,
    errorSummaryText: messages.errorSummary,
    tryAgainText: messages.tryAgain,
    cannotSendText: messages.cannotSend,
    requiredText: messages.requiredIndicator,
    submitText,
    endpoint,
    inputs,
    fields: fieldsList,
    problems: ordered,
    answers,
    hiddenFields: [
      { name: "form", value: formId },
      { name: "locale", value: locale },
      { name: "page", value: page },
      { name: "instance", value: instance },
    ],
    formAttributes: {
      method: "post",
      action: endpoint,
      className: "aronia-form-form",
      noValidate: true,
      "data-aronia-form": "",
      "data-aronia-endpoint": endpoint,
      "data-aronia-try-again": messages.tryAgain,
      "data-aronia-cannot-send": messages.cannotSend,
      "data-aronia-summary": messages.errorSummary,
      "data-aronia-summary-id": summaryId,
    },
    honeypot: HONEYPOT_ATTRIBUTES,
    summaryId,
    labelOf,
    idOf,
    errorIdOf,
    helpIdOf,
    nameOf,
    answerOf,
    problemOf,
    fieldAttributes: (key) => ({
      "data-aronia-input": key ?? "",
      "data-aronia-label": labelOf(key),
      "data-aronia-error-id": errorIdOf(key),
    }),
    fieldOf: (key) => fieldsList.find((field) => field.key === (key ?? "")) ?? null,
  };
}

export { ENGLISH_MESSAGES, formatMessage, messagesFor };
export type { FormMessages, FormMessagesInput };
export { isCheckbox, isChoice, isMultipleChoice, isRichText };
