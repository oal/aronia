// @aronia-cms/forms, framework-free: the posted body, the same-origin rule, the answers, the sent cookie, the
// visitor messages, the /__aronia/form endpoint and the script that sends a form in place.
// React components are in "@aronia-cms/forms/react".

export {
  MAX_BODY_BYTES, MAX_SITE_LENGTH, MAX_LOCALE_LENGTH, MAX_HIDDEN_LENGTH, MAX_PREVIEW_TOKEN_LENGTH,
  MAX_INSTANCE_LENGTH, MAX_KEY_LENGTH, MAX_PAGE_LENGTH,
  FormBodyError, readSubmission, parseSubmission, mediaTypeOf, isJsonContentType,
  hasUnusableCharacters, isUsableText, pageText, newSubmissionId,
} from "./body.js";
export type { FormSubmissionBody, ParseSubmissionOptions } from "./body.js";

export { isSameOriginPost, sameOriginOf, withParameter } from "./origin.js";
export type { HeaderLookup, SameOriginOptions } from "./origin.js";

export {
  SENT_COOKIE, SENT_COOKIE_MAX_AGE, SENT_QUERY,
  sentCookieValue, sentCookieHeader, cookiesOf, hasSentCookie, sentCookieMatches,
  hasSentQuery, bypassesFormCache, showsSentMessage, normalizeInstance, newSentQueryValue,
} from "./cookie.js";

export {
  ENGLISH_MESSAGES, NORWEGIAN_MESSAGES, formatMessage, messagesFor,
} from "./messages.js";
export type { FormMessages, FormMessagesInput } from "./messages.js";

export {
  FORM_ENDPOINT, HONEYPOT_ATTRIBUTES, summaryIdOf, summaryItemText, inputIdOf, answerValues, answerChecked,
  autocompleteFor, createFormContext,
} from "./context.js";
export { isLocalPath, safeRedirectPath } from "./path.js";
export type {
  FormAnswers, FormState, FormPost, FormOptions, FormProblem, FormAttributes, FieldAttributes, FormField, FormContext,
  HoneypotAttributes,
} from "./context.js";

export {
  INPUT_TYPES, isLiveForm, isChoice, isMultipleChoice, isCheckbox, isRichText, isAnswerInput, optionsOf,
} from "./types.js";
export type { FormOption, FormInputFields, FormInput, FormFields, FormEntry } from "./types.js";

export {
  CMS_SUBMIT_PATH, VISITOR_ADDRESS_HEADER, VISITOR_GROUPS_HEADER, MAX_CMS_TIMEOUT_MS,
  createFormEndpoint, jsonAnswer, emptyAnswer, asciiLocation,
} from "./endpoint.js";
export type { FormEndpointOptions, FormOutcome } from "./endpoint.js";

export { enhanceForms, sendForm, collectAnswers } from "./send.js";
