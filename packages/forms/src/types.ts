// What the Query API returns for a form entry, and what a site passes to draw or send it. Kept structural, so a
// generated `FormEntry` from `aronia codegen` fits as it is, and another adapter can read the same shape.

/** One option of a choice input: its key is the value a submission holds. */
export interface FormOption {
  key: string;
  type: "formOption";
  fields: {
    label: string;
  };
}

/** The fields every input may carry. Other fields are the input's own. */
export interface FormInputFields {
  label?: string | null;
  helpText?: string | null;
  required?: boolean;
  name?: string | null;
  minLength?: number | null;
  maxLength?: number | null;
  min?: number | string | null;
  max?: number | string | null;
  minChoices?: number | null;
  maxChoices?: number | null;
  options?: readonly FormOption[] | null;
  text?: unknown;
}

/** A component in a form's `inputs`: its key, its type and its fields. */
export interface FormInput {
  key: string;
  type: string;
  fields: FormInputFields;
}

/** A form entry's fields, as the Query API sends them. */
export interface FormFields {
  title: string;
  inputs: readonly FormInput[];
  submitText: string;
  successMessage?: string | null;
  successPage?: unknown | null;
  retentionDays?: number | null;
}

/**
 * A form entry, or a reference stub to one. A stub has no `fields` (only `id`, `type` and `sys`): the form wasn't
 * read whole, or isn't live, and nothing is drawn for it.
 */
export interface FormEntry {
  id: string;
  type?: string;
  locale?: string;
  fields?: FormFields | null;
  sys?: {
    status?: string;
    title?: string | null;
    url?: string | null;
    locale?: string | null;
  } | null;
}

/** Whether a value is a form read whole and live, with its inputs: the form draws only then. */
export function isLiveForm(value: FormEntry | null | undefined): value is FormEntry & { fields: FormFields } {
  if (value === null || value === undefined || typeof value !== "object") return false;
  const status = value.sys?.status;
  if (status !== undefined && status !== "published") return false;
  const fields = value.fields;
  return fields !== null && fields !== undefined && typeof fields === "object" && Array.isArray(fields.inputs);
}

/** The built-in input types the default markup draws. */
export const INPUT_TYPES = {
  shortText: "formShortTextInput",
  longText: "formLongTextInput",
  email: "formEmailInput",
  phone: "formPhoneInput",
  number: "formNumberInput",
  date: "formDateInput",
  choice: "formChoiceInput",
  multipleChoice: "formMultipleChoiceInput",
  checkbox: "formCheckboxInput",
  richText: "formRichTextInput",
} as const;

export const isChoice = (input: FormInput): boolean => input.type === INPUT_TYPES.choice;
export const isMultipleChoice = (input: FormInput): boolean => input.type === INPUT_TYPES.multipleChoice;
export const isCheckbox = (input: FormInput): boolean => input.type === INPUT_TYPES.checkbox;
export const isRichText = (input: FormInput): boolean => input.type === INPUT_TYPES.richText;
/** Whether an input asks for an answer (everything but rich text). */
export const isAnswerInput = (input: FormInput): boolean => !isRichText(input);

/** The options of a choice input that have a key and a label. */
export function optionsOf(input: FormInput): { key: string; label: string }[] {
  const options = input.fields.options ?? [];
  const result: { key: string; label: string }[] = [];
  for (const option of options) {
    if (option === null || option === undefined || typeof option.key !== "string" || option.key.length === 0) continue;
    result.push({ key: option.key, label: option.fields?.label ?? "" });
  }
  return result;
}
