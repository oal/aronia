// How a posted body becomes answers for /__aronia/form and the CMS submit endpoint (docs/spec/14-forms.md#body).
// The same limits and the same errors as Aronia.Forms.FormSubmissionBodies, whose cases are
// tests/fixtures/forms/bodies.json. A posted value is never repeated in an error.

/** The most bytes of a submission's body. */
export const MAX_BODY_BYTES = 256 * 1024;
export const MAX_SITE_LENGTH = 100;
export const MAX_LOCALE_LENGTH = 100;
export const MAX_HIDDEN_LENGTH = 10_000;
export const MAX_PREVIEW_TOKEN_LENGTH = 1000;
export const MAX_INSTANCE_LENGTH = 100;
export const MAX_KEY_LENGTH = 200;
/** The most characters of a page address kept for spam checks. */
export const MAX_PAGE_LENGTH = 2048;

const ANSWER_PREFIX = "answers[";
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** What reading a posted body gives: the fields every front end agrees on, answers as lists of texts. */
export interface FormSubmissionBody {
  id: string | null;
  form: string;
  site: string | null;
  locale: string;
  page: string;
  instance: string;
  answers: Record<string, string[]>;
  hidden: string | null;
  previewToken: string | null;
}

/** Why a posted body was refused: its HTTP status (400, 413 or 415) and a text that never repeats a value. */
export class FormBodyError extends Error {
  readonly status: number;
  readonly detail: string;

  constructor(status: number, detail: string) {
    super(detail);
    this.name = "FormBodyError";
    this.status = status;
    this.detail = detail;
  }
}

export interface ParseSubmissionOptions {
  /** Accept `application/x-www-form-urlencoded` beside JSON (a site's address does, the CMS's endpoint takes JSON only). */
  forms?: boolean;
  /** Require `site` (the CMS's endpoint does). */
  requireSite?: boolean;
  /** Require `id` (the CMS's endpoint does). */
  requireId?: boolean;
}

/** The text types a form body takes. */
export function mediaTypeOf(contentType: string | null | undefined): string {
  return (contentType ?? "").split(";", 1)[0]?.trim().toLowerCase() ?? "";
}

/** Whether a content type is a fetch's JSON. */
export function isJsonContentType(contentType: string | null | undefined): boolean {
  return mediaTypeOf(contentType) === "application/json";
}

/** Whether a text holds NUL or an unpaired UTF-16 surrogate. */
export function hasUnusableCharacters(value: string): boolean {
  for (let i = 0; i < value.length; i++) {
    const code = value.charCodeAt(i);
    if (code === 0) return true;
    if (code >= 0xd800 && code <= 0xdbff) {
      const next = i + 1 < value.length ? value.charCodeAt(i + 1) : 0;
      if (next < 0xdc00 || next > 0xdfff) return true;
      i++;
    } else if (code >= 0xdc00 && code <= 0xdfff) {
      return true;
    }
  }
  return false;
}

/** Whether a text has no NUL and no unpaired surrogate. */
export function isUsableText(value: string | null | undefined): boolean {
  return value === null || value === undefined || !hasUnusableCharacters(value);
}

/** The page address as spam checks get it: trimmed, query and fragment dropped, cut to 2048 without splitting a pair. */
export function pageText(text: string): string {
  let path = text.trim();
  const cut = path.search(/[?#]/);
  if (cut >= 0) path = path.slice(0, cut);
  if (path.length > MAX_PAGE_LENGTH) {
    let length = MAX_PAGE_LENGTH;
    const last = path.charCodeAt(length - 1);
    if (last >= 0xd800 && last <= 0xdbff) length--;
    path = path.slice(0, length);
  }
  return path;
}

const bad = (status: number, detail: string): never => {
  throw new FormBodyError(status, detail);
};

const textBad = (detail: string): never => bad(400, detail);

function checkUsable(text: string): void {
  if (!isUsableText(text)) textBad("The text has characters that can't be used.");
}

function requiredTextOf(text: unknown, maxLength: number): string {
  if (typeof text !== "string" || text.trim().length === 0) return textBad("A required text is missing.");
  if (text.length > maxLength) return textBad("A text is longer than it may be.");
  checkUsable(text);
  return text.trim();
}

function optionalTextOf(text: unknown, maxLength: number): string | null {
  if (text === null || text === undefined) return null;
  if (typeof text !== "string") return textBad("A text is not a text.");
  if (text.length > maxLength) return textBad("A text is longer than it may be.");
  checkUsable(text);
  return text;
}

function uuidOf(text: unknown): string {
  if (typeof text !== "string" || !UUID.test(text)) return textBad("An id is not a UUID.");
  const id = text.toLowerCase();
  return id === "00000000-0000-0000-0000-000000000000" ? textBad("An id is empty.") : id;
}

function optionalUuidOf(text: unknown): string | null {
  if (text === null || text === undefined) return null;
  return uuidOf(text);
}

function instanceOf(text: string | null): string {
  if (text === null || text.length === 0) return "0";
  // One to three ASCII digits only: text from a post never reaches the sent cookie.
  if (text.length > 3 || !/^[0-9]+$/.test(text)) return textBad("The instance is one to three digits.");
  return String(Number.parseInt(text, 10));
}

function pageOf(text: unknown): string {
  if (typeof text !== "string" || text.trim().length === 0) return textBad("The page is missing.");
  checkUsable(text);
  return pageText(text);
}

/** Parses a JSON body as the site or the CMS's endpoint takes it. */
function parseJson(text: string, options: Required<ParseSubmissionOptions>): FormSubmissionBody {
  let value: unknown;
  try {
    value = JSON.parse(text);
  } catch {
    return textBad("The body isn't valid JSON.");
  }
  if (value === null || typeof value !== "object" || Array.isArray(value)) return textBad("The body is a JSON object with the submission.");
  const body = value as Record<string, unknown>;
  const own = (name: string): unknown => (Object.hasOwn(body, name) ? body[name] : undefined);
  const id = optionalUuidOf(own("id"));
  if (options.requireId && id === null) return textBad("The id is a non-empty UUID.");
  const form = uuidOf(own("form"));
  const site = options.requireSite
    ? requiredTextOf(own("site"), MAX_SITE_LENGTH)
    : optionalTextOf(own("site"), MAX_SITE_LENGTH);
  const locale = requiredTextOf(own("locale"), MAX_LOCALE_LENGTH);
  const page = pageOf(own("page"));
  const hidden = optionalTextOf(own("hidden"), MAX_HIDDEN_LENGTH);
  const previewToken = optionalTextOf(own("previewToken"), MAX_PREVIEW_TOKEN_LENGTH);
  const instance = instanceOf(optionalTextOf(own("instance"), MAX_INSTANCE_LENGTH));
  const answersValue = own("answers");
  if (answersValue === null || answersValue === undefined || typeof answersValue !== "object" || Array.isArray(answersValue)) {
    return textBad("The answers are an object of answers by input key.");
  }
  // Without a prototype, so keys such as __proto__, constructor and toString are ordinary answer keys.
  const answers: Record<string, string[]> = Object.create(null) as Record<string, string[]>;
  for (const [key, answer] of Object.entries(answersValue as Record<string, unknown>)) {
    if (key.length === 0 || key.length > MAX_KEY_LENGTH || !isUsableText(key)) return textBad("An answer's input key can't be used.");
    if (answer === null) {
      answers[key] = [];
    } else if (typeof answer === "string") {
      answers[key] = [answer];
    } else if (Array.isArray(answer)) {
      const list: string[] = [];
      for (const item of answer) {
        if (typeof item !== "string") return textBad("Each answer is a text or a list of texts.");
        list.push(item);
      }
      answers[key] = list;
    } else {
      return textBad("Each answer is a text or a list of texts.");
    }
  }
  return { id, form, site, locale, page, instance, answers, hidden, previewToken };
}

/** Parses an `application/x-www-form-urlencoded` body as a plain form post sends it. */
function parseForm(text: string, options: Required<ParseSubmissionOptions>): FormSubmissionBody {
  let fields: URLSearchParams;
  try {
    fields = new URLSearchParams(text);
  } catch {
    return textBad("The body isn't a valid form.");
  }
  let idField: string | null = null;
  let formField: string | null = null;
  let siteField: string | null = null;
  let localeField: string | null = null;
  let pageField: string | null = null;
  let hiddenField: string | null = null;
  let previewTokenField: string | null = null;
  let instanceField: string | null = null;
  // Without a prototype, so keys such as __proto__, constructor and toString are ordinary answer keys.
  const answers: Record<string, string[]> = Object.create(null) as Record<string, string[]>;
  for (const [name, value] of fields) {
    const append = (previous: string | null): string => (previous === null ? value : `${previous},${value}`);
    switch (name) {
      case "id":
        idField = append(idField);
        break;
      case "form":
        formField = append(formField);
        break;
      case "site":
        siteField = append(siteField);
        break;
      case "locale":
        localeField = append(localeField);
        break;
      case "page":
        pageField = append(pageField);
        break;
      case "hidden":
        hiddenField = append(hiddenField);
        break;
      case "previewToken":
        previewTokenField ??= value;
        break;
      case "instance":
        instanceField = append(instanceField);
        break;
      default:
        if (name.length > ANSWER_PREFIX.length + 1 && name.startsWith(ANSWER_PREFIX) && name.endsWith("]")) {
          const key = name.slice(ANSWER_PREFIX.length, -1);
          if (key.length === 0 || key.length > MAX_KEY_LENGTH || !isUsableText(key)) {
            return textBad("An answer's input key can't be used.");
          }
          (answers[key] ??= []).push(value);
        }
        break;
    }
  }
  const id = idField === null || idField.length === 0 ? null : uuidOf(idField);
  if (options.requireId && id === null) return textBad("The id is a non-empty UUID.");
  if (formField === null) return textBad("The form is a non-empty UUID.");
  const form = uuidOf(formField);
  let site: string | null;
  if (options.requireSite) site = requiredTextOf(siteField ?? "", MAX_SITE_LENGTH);
  else site = siteField === null ? null : optionalTextOf(siteField, MAX_SITE_LENGTH);
  const locale = requiredTextOf(localeField ?? "", MAX_LOCALE_LENGTH);
  const page = pageOf(pageField ?? "");
  const hidden = hiddenField === null ? null : optionalTextOf(hiddenField, MAX_HIDDEN_LENGTH);
  const previewToken = previewTokenField === null ? null : optionalTextOf(previewTokenField, MAX_PREVIEW_TOKEN_LENGTH);
  const instance = instanceOf(instanceField === null ? null : optionalTextOf(instanceField, MAX_INSTANCE_LENGTH));
  return { id, form, site, locale, page, instance, answers, hidden, previewToken };
}

/**
 * Reads a content type and body as a submission. Throws a FormBodyError with status 400, 413 or 415; no message
 * holds a posted value.
 */
export function parseSubmission(body: string | Uint8Array, contentType: string | null | undefined, options: ParseSubmissionOptions = {}): FormSubmissionBody {
  const settings: Required<ParseSubmissionOptions> = { forms: options.forms ?? false, requireSite: options.requireSite ?? false, requireId: options.requireId ?? false };
  const bytes = typeof body === "string" ? new TextEncoder().encode(body) : body;
  if (bytes.byteLength > MAX_BODY_BYTES) throw new FormBodyError(413, `The body is larger than ${MAX_BODY_BYTES} bytes.`);
  const mediaType = mediaTypeOf(contentType);
  const json = mediaType === "application/json";
  if (!json && !(settings.forms && mediaType === "application/x-www-form-urlencoded")) {
    return bad(415, settings.forms ? "The body is application/json or application/x-www-form-urlencoded." : "The body is application/json.");
  }
  if (json) {
    let text: string;
    try {
      text = new TextDecoder("utf-8", { fatal: true }).decode(bytes);
    } catch {
      return textBad("The body isn't valid JSON.");
    }
    return parseJson(text, settings);
  }
  return parseForm(new TextDecoder("utf-8").decode(bytes), settings);
}

/** Reads a Request's body (at most 256 KiB) and parses it. */
export async function readSubmission(request: Request, options: ParseSubmissionOptions = {}): Promise<FormSubmissionBody> {
  const settings: Required<ParseSubmissionOptions> = { forms: options.forms ?? false, requireSite: options.requireSite ?? false, requireId: options.requireId ?? false };
  const mediaType = mediaTypeOf(request.headers.get("content-type"));
  const json = mediaType === "application/json";
  if (!json && !(settings.forms && mediaType === "application/x-www-form-urlencoded")) {
    return bad(415, settings.forms ? "The body is application/json or application/x-www-form-urlencoded." : "The body is application/json.");
  }
  const length = Number(request.headers.get("content-length") ?? "0");
  if (Number.isFinite(length) && length > MAX_BODY_BYTES) throw new FormBodyError(413, `The body is larger than ${MAX_BODY_BYTES} bytes.`);
  const bytes = await readBytes(request, MAX_BODY_BYTES);
  if (bytes === "tooLarge") throw new FormBodyError(413, `The body is larger than ${MAX_BODY_BYTES} bytes.`);
  if (bytes === "unreadable") return textBad("The body isn't valid JSON.");
  return parseSubmission(bytes, request.headers.get("content-type"), options);
}

/** At most `max` bytes of a request's body: "tooLarge" as soon as it has more, "unreadable" on bad UTF-8. */
async function readBytes(request: Request, max: number): Promise<Uint8Array | "tooLarge" | "unreadable"> {
  if (request.body === null) return new Uint8Array(0);
  const reader = request.body.getReader();
  const chunks: Uint8Array[] = [];
  let read = 0;
  try {
    for (;;) {
      const { done, value } = await reader.read();
      if (done) break;
      read += value.byteLength;
      if (read > max) {
        void reader.cancel().catch(() => {});
        return "tooLarge";
      }
      chunks.push(value);
    }
  } catch {
    return "unreadable";
  }
  const all = new Uint8Array(read);
  let at = 0;
  for (const chunk of chunks) {
    all.set(chunk, at);
    at += chunk.byteLength;
  }
  return all;
}

/** The submission's id from the browser, or a new one for a plain form post. */
export function newSubmissionId(): string {
  if (globalThis.crypto !== undefined && typeof globalThis.crypto.randomUUID === "function") return globalThis.crypto.randomUUID();
  const bytes = new Uint8Array(16);
  if (globalThis.crypto !== undefined && typeof globalThis.crypto.getRandomValues === "function") globalThis.crypto.getRandomValues(bytes);
  else for (let i = 0; i < 16; i++) bytes[i] = Math.floor(Math.random() * 256);
  bytes[6] = ((bytes[6] ?? 0) & 0x0f) | 0x40;
  bytes[8] = ((bytes[8] ?? 0) & 0x3f) | 0x80;
  const hex = Array.from(bytes, (b) => b.toString(16).padStart(2, "0")).join("");
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}
