# @aronia-cms/forms

Forms for [Aronia](https://github.com/oal/aronia), an open-source CMS for people and agents on .NET: the
framework-free contract of `POST /__aronia/form`, the unstyled, accessible React components that draw a form, and the Astro components that draw it on Astro.
The rules are in [docs/spec/14-forms.md](https://github.com/oal/aronia/blob/main/docs/spec/14-forms.md).

```sh
npm install @aronia-cms/forms
```

## Framework-free (`@aronia-cms/forms`)

- `readSubmission` and `parseSubmission`: a JSON body or an `application/x-www-form-urlencoded` one, within the
  contract's limits (256 KiB, field lengths, answer keys), giving the answers as lists of texts. A refusal throws a
  `FormBodyError` with status `400`, `413` or `415` and a message that never repeats a posted value.
- `isSameOriginPost`: the same-origin rule (`Sec-Fetch-Site`, else `Origin` against the request's origin, scheme,
  host and port included, or one of the configured `publicOrigins`, else a non-browser client). `X-Forwarded-Host`
  is never trusted.
- `sentCookieHeader`, `sentCookieValue`, `showsSentMessage`, `bypassesFormCache`, `withParameter`: the minute-long
  `aronia_form_sent` cookie holding only `<formId>:<instance>`, and the `aronia_form` query parameter.
- `messagesFor`, `formatMessage`, `ENGLISH_MESSAGES`, `NORWEGIAN_MESSAGES`: the visitor's messages, English and
  Norwegian built in; pass extra locales to add or change texts.
- `createFormEndpoint`: the handler for the site's `POST /__aronia/form`. It checks the origin, reads the body,
  sends the submission to the CMS (`/api/authoring/v1/forms/submit`) with the service token, the visitor's address
  from the function the site gives, and the visitor groups, waits at most 10 seconds, and answers JSON for a fetch or
  a `303` or the posted page again for a plain form post.
- `enhanceForms`: the script that sends a `form[data-aronia-form]` in place as JSON.

## Server request scope (`@aronia-cms/forms/server`)

For server-rendered front ends (Astro): `withFormRequestScope(post, run, request?)` runs a page in a fresh scope holding the post a plain post draws again (or `null`) and the request the visitor sent, which a rewritten page reads the sent message from; `currentFormPost()`, `currentFormRequest()`, `formStateOf(request, formId, instance)`, `bypassesPageCacheForForm(request)` and `warnOnDuplicateForm(formId, instance)` read it. In development `warnOnDuplicateForm` warns once when two copies of one form on a page share an instance.

## React (`@aronia-cms/forms/react`)

```tsx
import { Form } from "@aronia-cms/forms/react";

export function Contact({ form, locale, page, preview, state }) {
  return <Form value={form} locale={locale} page={page} preview={preview} state={state} />;
}
```

- `value` is the form entry read whole. A stub, a draft or `null` draws nothing: a form that isn't live draws nothing.
- `state` is what the page shows after a post: `answers`, `problems`, `notice` or `sent`, read on the server (for
  TanStack Start, `formStateOf(formId, instance)` from `@aronia-cms/tanstack-start/server`). A state may name the
  `instance` it is for; a form of another instance ignores it.
- Two copies of one form on a page: give each its own `instance` (`0`, `1`, …) and read each copy's state with that
  same instance. Two mounted forms with the same id and instance warn once in development. In production, a site
  without two `instance` values would give both copies the same ids and answers.

  ```tsx
  <Form value={form} locale={locale} page={page} instance={0} state={stateFor0} />
  <Form value={form} locale={locale} page={page} instance={1} state={stateFor1} />
  ```

- `components={{ formEmailInput: MyEmailInput }}` replaces the markup of one input type; `children` (a node or a
  function of the `FormContext`) replaces the whole form. The context gives `formAttributes`, `hiddenFields`,
  `honeypot` (the ready hidden honeypot element), `fieldAttributes(key)`, ids, names, answers, problems and state.
- `messages` adds languages or changes texts by locale. `renderRichText` draws a rich text input's text.
- The markup is unstyled and accessible: labels, required indicators, `aria-describedby`, `aria-invalid`,
  an error summary before the inputs that takes focus, errors in text beside each input, a honeypot out of the way of
  screen readers and keyboards, and semantic classes such as `aronia-form`, `aronia-form-form`,
  `aronia-form-field`, `aronia-form-required`, `aronia-form-help`, `aronia-form-error`, `aronia-form-errors`,
  `aronia-form-notice`, `aronia-form-sent`, `aronia-form-preview` and `aronia-form-protection`.
- Without JavaScript the form posts normally. With it, the shared script sends it in place and shows the message,
  the errors or the try-again notice without loading the page again.

## Astro (`@aronia-cms/forms/astro`)

```astro
---
import Form from "@aronia-cms/forms/astro";
---
<Form value={form} locale="en" page="/contact" preview={false} />
```

- `value` is the form entry read whole. A stub, a draft or `null` draws nothing.
- `instance` says which copy of the form on the page this is: `0` (default), `1`, ... Give each copy of one form on a page its own `instance`, as on React. In development, two copies with the same form id and instance warn once in the console, naming the form and instance.
- `state` is what the page shows after a post; left out, `<Form>` reads it from the request's form request scope or the sent cookie and the `aronia_form` query parameter. `components={{ formEmailInput: MyEmailInput }}` replaces one input type's markup (the component gets `field` and `context`); `form` replaces the whole form with an Astro component that gets `context`. `messages` adds languages or changes texts, and `class` adds a class to the wrapper.
- The component's external module calls `enhanceForms()` and puts the posted page's address back after a plain post's 422, 429 or 503 page. The script is bundled by Astro, not inline.
- Put a form on a page rendered on demand. A prerendered page can't be drawn again, so without JavaScript a post with problems gets an empty `422` and a sent form shows no message.

## TanStack Start

In `src/server.ts`, mount the endpoint with `aroniaHandler`:

```ts
const aronia = aroniaHandler({
  forms: {
    // For the rate limit only: the visitor's address from the request, after whatever proxy the site trusts.
    visitorAddress: (request) => getRequestIP() ?? null,
  },
});
```

It reads the service token from `ARONIA_FORMS_TOKEN` (scope `forms:submit`) and the CMS from `ARONIA_URL` or
`baseUrl`. The site defaults to `forms.site` or the handler's `site`, else `main`; in preview the preview session's
site is used.

The page's loader reads a form's state in a server function with `formStateOf(formId, instance)` from
`@aronia-cms/tanstack-start/server`, and the page's template passes it to `<Form>`. A plain form post with problems
is drawn again as the posted page with status `422`, the errors and the answers; the page is not read from or put
into the page cache, and its answer is `no-store`.

Aronia is pre-release: APIs may change without notice before 1.0. Documentation, the specification and the source
are at [github.com/oal/aronia](https://github.com/oal/aronia). Licensed under MPL-2.0.
