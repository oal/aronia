# Forms package

Submission endpoint, React and Astro components, and server helpers for @aronia-cms/forms.

> **At a glance**
>
> `@aronia-cms/forms` renders and submits editor-built forms using framework-agnostic helpers, React and Astro components, and a server request scope.
>
> - Entry points: the root export defines the `POST /__aronia/form` contract, `/react` exports React components, `/server` provides server request helpers, and `/astro` exports Astro components ([Root entry](/docs/ref/js/forms#root-entry)).
> - `createFormEndpoint(options)` requires `cmsUrl`, a `forms:submit` `token`, and `visitorAddress` ([`createFormEndpoint` options](/docs/ref/js/forms#createformendpoint-options)).
> - The `<Form>` components render nothing for a stub, draft, or `null` and require a full form entry ([`@aronia-cms/forms/react`](/docs/ref/js/forms#aronia-cms-forms-react), [`@aronia-cms/forms/astro`](/docs/ref/js/forms#aronia-cms-forms-astro)).
> - Keep forms on server-rendered pages, because a prerendered page cannot re-render validation errors after a plain POST ([`@aronia-cms/forms/astro`](/docs/ref/js/forms#aronia-cms-forms-astro)).
> - See [Add a contact form](/docs/how-to/contact-form) for setup and [Forms](/docs/topics/forms) for submission storage and spam handling.

## `@aronia-cms/forms`

The forms package renders and submits forms built by editors in the admin. See [Add a contact form](/docs/how-to/contact-form) to set up the content model and CMS, [Change how a form looks](/docs/how-to/customize-forms) to customize styling, and [Forms](/docs/topics/forms) for what is stored. See also [JavaScript packages](/docs/ref/js), [`aroniaMiddleware` options](/docs/ref/js/astro#forms-middleware-options) for Astro, and [`aroniaHandler` options](/docs/ref/js/tanstack-start#forms-handler-options) for TanStack Start.

```sh
npm install @aronia-cms/forms
```

| Entry | For |
| --- | --- |
| `@aronia-cms/forms` | The framework-free contract of `POST /__aronia/form`, the endpoint handler, the sent cookie, and visitor messages. |
| `@aronia-cms/forms/react` | `<Form>` for React, which `@aronia-cms/tanstack-start` re-exports. |
| `@aronia-cms/forms/server` | The server request scope for server-rendered front ends such as Astro. |
| `@aronia-cms/forms/astro` | `<Form>` for Astro. |

### Root entry

- `parseSubmission(body, contentType, options)` and `readSubmission(request, options)` read a JSON body or, with `forms: true`, an `application/x-www-form-urlencoded` body within the contract's limits (256 KiB, field lengths, and answer keys), returning a `FormSubmissionBody` (`id`, `form`, `site`, `locale`, `page`, `instance`, `answers`, `hidden`, `previewToken`). The options `forms`, `requireSite`, and `requireId` all default to `false`. A refusal throws a `FormBodyError` with `status` `400`, `413`, or `415`, a `detail`, and a message that never repeats a posted value.
- `isSameOriginPost(url, headers, options?)` checks the same-origin rule. A sent `Sec-Fetch-Site` must be `same-origin`. Otherwise, a sent `Origin` must name the request's origin (scheme, host and port) or one of `options.publicOrigins`. With neither header, the caller is a non-browser client and is allowed. `X-Forwarded-Host` is never trusted. `withParameter(path, name, value)` sets one query parameter on a local path.
- The sent cookie and query parameter are `SENT_COOKIE` (`aronia_form_sent`, with `SENT_COOKIE_MAX_AGE` of `60` seconds) and `SENT_QUERY` (`aronia_form`). `sentCookieValue`, `sentCookieHeader`, `cookiesOf`, `hasSentCookie`, `sentCookieMatches`, `hasSentQuery`, `bypassesFormCache`, `showsSentMessage`, `normalizeInstance`, and `newSentQueryValue` read and write them.
- `messagesFor(locale, extra?)` and `formatMessage(template, ...args)` provide visitor messages. `ENGLISH_MESSAGES` and `NORWEGIAN_MESSAGES` are built in. `extra` is a `FormMessagesInput` mapping locales to partial `FormMessages`. A locale falls back one subtag at a time, then to English. `no` and `nn` use the Norwegian messages.
- `mediaTypeOf`, `isJsonContentType`, `hasUnusableCharacters`, `isUsableText`, `pageText`, and `newSubmissionId` are body helpers covering content-type media types, NUL or unpaired surrogate detection, page address trimming for spam checks, and submission UUID generation.
- `isLocalPath(value)` checks whether a string is a same-origin path (one leading `/`, no `//`, backslash, control character, or dot segment including `%2e`). `safeRedirectPath(value)` returns the path when it is local and at most 2048 characters, else `/`.
- `jsonAnswer(status, value, extra?)` and `emptyAnswer(status, extra?)` write a JSON or empty answer with `no-store` and the site's protective headers. `asciiLocation(location)` encodes a `Location` header as ASCII.
- `createFormEndpoint(options)` creates the handler for `POST /__aronia/form` (see [`createFormEndpoint` options](/docs/ref/js/forms#createformendpoint-options)).
- `enhanceForms()` attaches the submit listener that sends every `form[data-aronia-form]` in place as JSON. `sendForm(form)` sends one form, and `collectAnswers(form)` reads its `answers[<key>]` fields.

#### Constants and types

- Constants: `MAX_BODY_BYTES` (`256 * 1024`), `MAX_SITE_LENGTH` (`100`), `MAX_LOCALE_LENGTH` (`100`), `MAX_HIDDEN_LENGTH` (`10000`), `MAX_PREVIEW_TOKEN_LENGTH` (`1000`), `MAX_INSTANCE_LENGTH` (`100`), `MAX_KEY_LENGTH` (`200`), `MAX_PAGE_LENGTH` (`2048`), `FORM_ENDPOINT` (`/__aronia/form`), `HONEYPOT_ATTRIBUTES`, `CMS_SUBMIT_PATH` (`/api/authoring/v1/forms/submit`), `VISITOR_ADDRESS_HEADER` (`Aronia-Visitor-Address`), `VISITOR_GROUPS_HEADER` (`Aronia-Visitor-Groups`), and `MAX_CMS_TIMEOUT_MS` (`10000`).
- Form data helpers: `createFormContext(form, options)`, `isLiveForm`, `INPUT_TYPES` (`shortText`, `longText`, `email`, `phone`, `number`, `date`, `choice`, `multipleChoice`, `checkbox`, and `richText`, each mapped to its `form...Input` type key), `isChoice`, `isMultipleChoice`, `isCheckbox`, `isRichText`, `isAnswerInput`, `optionsOf`, `summaryIdOf`, `summaryItemText`, `inputIdOf`, `answerValues`, `answerChecked`, and `autocompleteFor`.
- Types: `FormEntry`, `FormFields`, `FormInput`, `FormInputFields`, `FormOption`, `FormContext`, `FormField`, `FormOptions`, `FormState`, `FormPost`, `FormAnswers`, `FormProblem`, `FormAttributes`, `FieldAttributes`, `HoneypotAttributes`, `FormMessages`, `FormMessagesInput`, `FormSubmissionBody`, `ParseSubmissionOptions`, `FormEndpointOptions`, `FormOutcome`, and `HeaderLookup`.

#### `createFormEndpoint` options

| Option | Default | What it does |
| --- | --- | --- |
| `cmsUrl` | (required) | The CMS origin, full submit URL, or a function returning it. |
| `token` | (required) | Service token with the `forms:submit` scope, or a function returning it. |
| `visitorAddress` | (required) | `(request) => address | null | undefined`. Used for rate limiting and spam checks only. `createFormEndpoint` throws a `TypeError` without it. |
| `site` | `main` | Site key to submit as, or a function of `(request, previewToken)`. |
| `fetch` | The global `fetch` | A `fetch` implementation. |
| `visitorGroups` | none | Callback `(request) => groups | null | undefined` returning the visitor's visibility groups from the site's own sign-in, sent in `Aronia-Visitor-Groups`. |
| `previewToken` | none | Callback `(request) => token | { token, site } | null | undefined` returning the preview resolved by the site for this post. |
| `renderPage` | none | `(request, post) => Response | Promise<Response>` re-renders the posted page for a plain post that needs it (`422`, `429`, or `503`). |
| `messages` | English and Norwegian built in | Extra visitor messages by locale, or a function of the locale. |
| `timeoutMs` | `10000` | Maximum wait time for the CMS in milliseconds. The default is also the maximum. |
| `path` | `/__aronia/form` | Route path for the forms endpoint. |
| `tagHeader` | `Cache-Tag` | Response header carrying cache tags on a re-rendered page, stripped from the answer. |
| `beforeRead` | none | `(request) => boolean | Promise<boolean>` refuses a post with `429` before reading its body when it returns `true`. |

### `@aronia-cms/forms/react`

```tsx
import { Form } from "@aronia-cms/forms/react";

<Form value={form} locale={locale} page={page} preview={preview} state={state} />
```

`value` is the form entry read whole. A stub, a draft, or `null` renders nothing, so a form that is not live renders nothing.

| Prop | Default | What it does |
| --- | --- | --- |
| `value` | none | The form entry, a reference stub, or `null`. Only a live form read whole is rendered. |
| `locale` | The form entry's locale | Language of the form and visitor messages. |
| `page` | `/` | The form's page path that a plain post returns to. |
| `instance` | `0` | Copy index of the form on the page, from `0` up to `999`. |
| `preview` | `false` | Whether the form is rendered in preview. Preview forms show a notice and store nothing. |
| `state` | none | Preserved answers, problems, notice, or sent message (`{ instance?, answers?, problems?, notice?, sent?, sentMessage? }`). A state naming another instance is ignored. A later `null` for the same form, copy, page, and language keeps the previous state. |
| `messages` | English and Norwegian built in | Extra messages by locale, or a function of the locale. |
| `endpoint` | `/__aronia/form` | Address the form posts to. |
| `className` | none | Extra class on the wrapper around the form. |
| `components` | none | Replaces the markup of one input type, such as `{ formEmailInput: MyEmailInput }`. The component receives `{ field, context }` (`FormInputComponentProps`). |
| `children` | none | Replaces the whole form with a React node or a function taking `ReactFormContext` (which includes `honeypot` as a React node). |
| `renderRichText` | The rich text's HTML, from `@aronia-cms/richtext` | Renders a rich-text input's content. |

The module also exports `FORM_ENDPOINT`, `createFormContext`, `enhanceForms`, and the types `FormEntry`, `FormField`, `FormInput`, `FormMessages`, `FormMessagesInput`, `FormState`, `FormDataContext`, `ReactFormContext`, `FormContext`, `FormInputComponentProps`, `FormInputComponents`, and `FormProps`.

A custom input receives `field` (`FormField`) and `context` (`FormContext`). `FormField` provides `input`, `key`, `index`, `id`, `name`, `label`, `helpText`, `helpId`, `required`, `requiredText`, `error`, `errorId`, `describedBy`, `values`, `text`, `checked`, `invalid`, `autocomplete`, and `options`. `FormContext` provides `form`, `formId`, `instance`, `locale`, `page`, `preview`, `sent`, `sentMessage`, `notice`, `messages`, `previewText`, `errorSummaryText`, `tryAgainText`, `cannotSendText`, `requiredText`, `submitText`, `endpoint`, `inputs`, `fields`, `problems`, `answers`, `hiddenFields`, `formAttributes`, `honeypot`, `summaryId`, `labelOf`, `idOf`, `errorIdOf`, `helpIdOf`, `nameOf`, `answerOf`, `problemOf`, `fieldAttributes`, and `fieldOf`. `ReactFormContext` is the same with `honeypot` as a React node. `FormOptions` holds `locale`, `page`, `instance`, `preview`, `state`, `messages`, and `endpoint` for `createFormContext`.

The markup is unstyled and accessible, with labels, required indicators, `aria-describedby`, `aria-invalid`, an error summary before the inputs that takes focus, errors beside each input, and a honeypot hidden from screen readers and keyboards. Its classes include `aronia-form`, `aronia-form-form`, `aronia-form-field`, `aronia-form-required`, `aronia-form-help`, `aronia-form-error`, `aronia-form-errors`, `aronia-form-notice`, `aronia-form-sent`, `aronia-form-preview`, `aronia-form-choices`, `aronia-form-choice`, `aronia-form-text`, and `aronia-form-protection`. Without JavaScript, the form posts normally. With JavaScript, the shared script submits it in place and shows the sent message, validation errors, or try-again notice without reloading the page.

### `@aronia-cms/forms/server`

For server-rendered front ends such as Astro:

- `withFormRequestScope(post, run, request?)` runs `run` in a fresh scope holding the post being rendered (or `null`) and the request the visitor sent (or `null`). `currentFormPost()` and `currentFormRequest()` read it.
- `formStateOf(request, formId, instance = 0)` returns the state of one form copy on the page being rendered, including problems, kept answers, or notice from a plain post, or the sent state when the request has both the sent cookie and the `aronia_form` query parameter. Returns `null` on an ordinary page.
- `bypassesPageCacheForForm(request)` reports whether the request carries the sent cookie or the form's query parameter and must bypass the page cache with `no-store`.
- `warnOnDuplicateForm(formId, instance = 0)` records a rendered copy in the request scope and, in development, warns once when two copies share a form ID and instance. Returns whether it warned.
- `isDevelopment()` reports whether this is a development server, checking `NODE_ENV` then Vite's `import.meta.env.DEV`.
- Types: `FormRequest`, `FormRequestScope`, `FormPost`, and `FormState`.

### `@aronia-cms/forms/astro`

```astro
---
import Form from "@aronia-cms/forms/astro";
---
<Form value={form} locale="en" page="/contact" preview={false} />
```

| Prop | Default | What it does |
| --- | --- | --- |
| `value` | none | The form entry read whole. A stub, a draft, or `null` renders nothing. |
| `locale` | The form entry's locale | Language of the form and visitor messages. |
| `page` | `/` | The form's page path that a plain post returns to. |
| `instance` | `0` | Copy index of the form on the page, from `0` up to `999`. Give each copy of the same form its own index. Two copies with the same form ID and instance warn once in development. |
| `preview` | `false` | Whether the form is rendered in preview. |
| `state` | Read from the request | Preserved answers, problems, notice, or sent message. When omitted, the component reads it from the request's form scope or from the sent cookie and `aronia_form` query parameter. Prerendered pages have none. |
| `messages` | English and Norwegian built in | Extra messages by locale, or a function of the locale. |
| `endpoint` | `/__aronia/form` | Address the form posts to. |
| `class` | none | Extra class on the wrapper around the form. |
| `components` | none | Replaces the markup of one input type, such as `{ formEmailInput: MyEmailInput }`. The component receives `field` and `context`. |
| `form` | none | Replaces the whole form with an Astro component that receives `context`. |

The component's external module calls `enhanceForms()` and restores the posted page's URL after a plain post's `422`, `429`, or `503` response. Astro bundles the script, so no inline script is needed. Place forms on on-demand pages. A prerendered page cannot be re-rendered, so without JavaScript a post with problems returns `422` with an empty body and a sent form shows no message.

Source: https://getaronia.com/docs/ref/js/forms
