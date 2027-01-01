# 14 Forms

The contract between a page's form and the site, and how Razor, TanStack Start and Astro draw and send it. The CMS sends no HTML: JavaScript front ends read the form as typed JSON and draw it with `@aronia-cms/forms`, and Razor sites draw it with `Aronia.Forms.Razor`. A fully static site isn't supported. The CMS keeps submissions in `Aronia.Forms`; what is stored, the admin's inbox and the email are in [10 Platform](10-platform.md#forms).

## Forms

There are two kinds of forms, for different things:

- **An editor's form** is a `FormEntry` of the optional `Aronia.Forms` package, built in the admin without a deploy. Front-end components draw it, and it posts to `/__aronia/form` on the site. Its page stays cacheable and it has no antiforgery token. Razor sites add `Aronia.Forms.Razor` (`AddRazorForms()`): `<FormView Value="Entry.Form" />` draws it with a view per input (`FormInputView<T>`). Astro sites draw it with `<Form value={form} />` from the forms package. A site replaces one input's view or the whole form. A form that isn't live draws nothing; what to say then is the page's text. A form has no closing time of its own: its entry's publish until is the end time.
- **An ordinary endpoint's form** is for typed input for business logic. It posts to the app's own endpoint with an antiforgery token, so the page is `no-store`; put it on a page of its own read a lot. It never posts to `/__aronia/form`.

Left out: uploads, conditional inputs, several pages, payments, replies to the visitor, and a limit on the number of submissions.

The contract for sending is written for every front end (Razor, TanStack Start and Astro). `tests/fixtures/forms` holds its cases: `bodies.json`, `origin.json`, `answers.json`, `summary.json` and `messages.json`.

### Address and origin

- The address is `POST /__aronia/form` on the site's own origin. A script sends `application/json`; a plain form sends `application/x-www-form-urlencoded`.
- Every answer to a post is `Cache-Control: no-store`. `GET` is `405` with `Allow: POST`.
- The same-origin rule is `PreviewRules.IsSameOriginPost` (and `isSameOriginPost` in `@aronia-cms/forms`): a sent `Sec-Fetch-Site` must be `same-origin`; else a sent `Origin` must name the request's origin, scheme, host and port included, or one of the configured `publicOrigins`; with neither it is a non-browser client and is allowed. Another origin is `403`. `X-Forwarded-Host` is never trusted directly: on ASP.NET it reaches the request only when `Aronia:ForwardedHeaders` applies it from a configured proxy with `ForwardHost` on, and a JavaScript site behind a proxy gives the request its public URL or lists its public origin in `publicOrigins` (the Astro and TanStack Start handlers take it as `publicOrigins`).
- A body that is neither `application/json` nor, for a plain form post, `application/x-www-form-urlencoded` is `415`.
- The site's normal protective headers are sent (`X-Content-Type-Options: nosniff`, `Referrer-Policy: strict-origin-when-cross-origin`), never `Referrer-Policy: no-referrer`, which would make a browser send `Origin: null` on a later form post.

Sending is an endpoint on the site, not an operation: an operation's result is kept for retries, and answers don't belong there. When the CMS doesn't answer, sending fails openly and the answers stay on the page. The site stores nothing.

### Body

A JSON body is `{"id","form","locale","page","instance","answers","hidden"?,"previewToken"?}`:

- `id`: the submission's UUID, made by the browser with JavaScript and reused on a retry. Without JavaScript the cached page holds none, so the site makes one for each post, and someone who posts twice sends twice.
- `form`: the form entry's UUID.
- `locale`: the language the page is in.
- `page`: the form's same-site path. It is where a plain form goes back to.
- `instance`: which copy of the form on the page, one to three digits (`0`, `1`, …, `999`). Absent or empty counts as the first copy, `0`. Anything else is `400`, so text from a post never reaches the sent cookie.
- `answers`: an object mapping an input key to a string or a list of strings. An absent answer is no value, an empty one is the empty string, and a checkbox is `true` or `on`. Repeated values become a list.
- `hidden`: the honeypot. Any non-blank value marks suspected spam.
- `previewToken`: reads that preview and stores and sends nothing. With a preview cookie the site takes the preview it resolved for this post, and nothing else from the cookie.

A plain form post sends hidden fields `form`, `locale`, `page` and `instance`, repeated fields named `answers[<key>]` for the answers, and `hidden` for the honeypot. Without `id` the site makes one for each post.

One id stores one submission: a repeat for the same site and form gets the first result. Answers to removed inputs are dropped and the form as published now is used.

### Limits

The limits are the CMS endpoint's, over shared code:

- 256 KiB of body, else `413`.
- `site` and `locale` at most 100 characters, `hidden` at most 10 000, `previewToken` at most 1 000.
- `page` is shortened to 2 048 characters for spam checks.
- Answer keys are 1 to 200 characters without NUL or unpaired surrogates.
- Every answer has the `FormLimits` of `Aronia.Forms`: at most 200 values of at most 20 000 UTF-16 code units each, and the input's own limits.

A malformed body is `400`. A posted value is never repeated in a problem. No answer or visitor address is in any log, exception, metric or trace, on the CMS's side or the site's.

### What the site adds

The site adds these, never the visitor:

- The site, from the request's host name.
- The visitor's groups, from the site's sign-in hook (`RazorSiteOptions.VisitorGroups`). A site-only host forwards them in `Aronia-Visitor-Groups`; an empty list is `signedIn`. Without that header the visitor counts as not signed in.
- The visitor's address, in `Aronia-Visitor-Address`, for the rate limit and a spam check only. It is `HttpContext.Connection.RemoteIpAddress` after the host's forwarded headers, never a header the visitor sent, and it is never logged or stored. A made-up `X-Forwarded-For` or `Forwarded` changes neither whom a post counts against nor which form is read.

### Answers

| Answer | With JavaScript (`application/json`) | Without JavaScript (plain form post) |
|---|---|---|
| Sent | `200` `{"status":"sent","successMessage":"…","successPage":"/path" \| null}`: the message in the form's place, or the page to go to | `303` to `successPage`, or to `page` with the sent cookie and a fresh query parameter, which shows the message |
| Problems | `422` `{"status":"problems","problems":{"<inputKey>":"<message>"}}`, shown in the form with the answers kept | the posted page again, `422`, with the errors, the answers and an error summary that takes focus |
| Too many | `429` `{"status":"retry"}` when the site's limit refuses before reading the body (the visitor's language isn't known yet; the script has the right text), or `{"status":"retry","message":"<FormMessages.TryAgain>"}` when the language is known; answers kept | `429` with the posted page again, `TryAgain` and the answers kept when the page can still be read (the `query` policy must allow it), else a bare `429` |
| The CMS didn't answer | `503` `{"status":"retry","message":"<FormMessages.TryAgain>"}`, answers kept | the posted page again, `503`, with `TryAgain` and the answers kept |
| Unavailable | `404` `{"status":"unavailable"}` | `404` |
| Bad body or media type | `400` or `415` `{"status":"error"}` | `400` or `415` |
| Another origin | `403` `{"status":"error"}` | `403` |
| Not a post | `405` with `Allow: POST` | `405` with `Allow: POST` |
| Too large | `413` `{"status":"error"}` | `413` |

Messages that the site writes itself come from `FormMessages`: English and Norwegian are built in, and a site adds languages with `FormsOptions.AddMessages`. The texts are `Required`, `OneValue`, `TooManyValues`, `TooShort`, `TooLong`, `Email`, `Phone`, `Number`, `NumberRange`, `NumberMin`, `NumberMax`, `Date`, `DateRange`, `DateMin`, `DateMax`, `Choice`, `Choices`, `TooFewChoices`, `TooManyChoices`, `Checkbox`, `Sent`, `InvalidCharacters`, `ErrorSummary`, `TryAgain`, `Preview`, `RequiredIndicator` and `CannotSend`. `FormMessages` also holds the email's texts: `EmailSubject`, `EmailIntro`, `EmailSent`, `EmailLink` and `EmailCheckboxYes`.

### The page cache and the message

- A page with a form is still served from the page cache, and no visitor may ever see another's answers, errors or message.
- Every answer to a post, and the page shown after a `303`, is `no-store` and is never kept.
- The page finds out that a form was sent from the cookie `aronia_form_sent`, whose value is `<formId>:<instance>`. The cookie lasts a minute (`Max-Age=60`), is `HttpOnly`, `SameSite=Lax`, `Path=/` and `Secure` on HTTPS, and names only the form and its place. The message is never taken from the address.
- The message shows only when the request has both the sent cookie and the `aronia_form` query parameter, so a host's output cache cannot show it to others and a form in a footer doesn't show it on every page.
- A request with the `aronia_form_sent` cookie, or with the form's query parameter, is never answered from the page cache and is `no-store`. `Vary: Cookie` is not the answer: it would keep every page with a form out of a shared cache for everyone with any cookie.
- The `303` to the form's own page adds the query parameter `aronia_form=<random>` with a new random value for every post, so a cache in front of the site has no entry for that address. An address that someone shares shows only the form. A page asked for with the parameter is `no-store`, is not kept by the page cache, and its canonical address is without the parameter. `forms.js` doesn't need it, since it shows the message in place.
- Where the visitor goes back to is the posted `page` or `successPage`, accepted only as a same-site path: one leading `/`, no `//`, backslash, control character or dot segment. A JSON answer sends `successPage` only when it is one (else `null`), and the script follows only one. It can never become an open redirect. A `422` page is the page the form is on.

### Two forms on one page

The copies of one form are numbered in render order (`0`, `1`, …), taken before the view awaits anything. Each form is counted for itself, since a layout and a page may render in a different order when the page is drawn again, and the answers would then land on the wrong form. Razor numbers the copies itself (`FormRenderSession`). A React site numbers them with the `instance` prop on each `<Form>` (`0`, `1`, …), and reads each copy's state with `formStateOf(formId, instance)`; a state that names another instance is ignored by that form, so two copies given the same state still put answers and errors on the posted one only. In development, two mounted forms with the same id and instance warn once in the console to set `instance`. Astro sites number them the same way: each copy takes its `instance` prop (`0` when left out), and in development two copies of one form with the same instance warn in the console, naming the form and the instance. Input ids include the form's id, its instance and the input's place, so two forms or the same form twice have unique ids. A `422` page puts the answers and errors on the posted instance only.

### Accessibility and appearance

- Every control has a label, the matching input type and an `autocomplete` hint where the name is known; an unknown name gets no `autocomplete` attribute, not `off`. A required input has the HTML `required` attribute, and its label, a choice group's legend and a checkbox label also show the text of `FormMessages.RequiredIndicator` (`Required`, `Må fylles ut`) in an element with the class `aronia-form-required`. That element is `aria-hidden="true"` on a control with `required` and on a one-choice group, so a screen reader doesn't hear required twice.
- A one-choice group is a `fieldset` with `role="radiogroup"` and `aria-required="true"` when required. A several-choices group has no `aria-required` (it isn't allowed on a `fieldset`), and its visible required text is read.
- `aria-describedby` names the help text and the error text, and is left out when there are neither. Every control that states one value has `aria-invalid="true"` on an error. For radio buttons and several checkboxes the fieldset carries the help text, the error text and `aria-invalid` for the group. A required checkbox without an error has `aria-invalid="false"`, since Chromium otherwise exposes it as invalid; the script keeps that value when it clears errors.
- An error summary comes before the inputs, links each error to its control, and takes focus with `tabindex="-1"` and `autofocus`. An item reads `<label>: <message>`, except that a label already ending in `.`, `?`, `!`, `:` or `…` leaves out the colon and keeps the space (`What is it about? This field is required.`); an empty label leaves the message alone. The cases are in `tests/fixtures/forms/summary.json`. Errors are also written beside their inputs. After a plain send the sent message has `tabindex="-1"` and `autofocus` too.
- The honeypot is out of the way of screen readers, keyboards and password managers: its wrapper is `hidden` and `aria-hidden="true"`, and its input has `tabindex="-1"`, `autocomplete="off"` and `aria-hidden="true"`.
- Components are unstyled. Every element carries semantic classes such as `aronia-form`, `aronia-form-form`, `aronia-form-field`, `aronia-form-required`, `aronia-form-help`, `aronia-form-error`, `aronia-form-errors`, `aronia-form-notice`, `aronia-form-sent`, `aronia-form-preview` and `aronia-form-protection`.
- `forms.js` is one external module at `/__aronia/forms.js?v=<hash>`. Nothing needs an inline script, and the page works fully without JavaScript. The script listens for `submit` on the document (so a form added later works too), ignores a submit whose default is already prevented, reads the form's `action` attribute and its hidden fields instead of `data-*` copies, makes a submission UUID, reuses it for retries, and clears it after a success so that going back and sending again makes a new submission. It finds each input's wrapper by `FormContext.FieldAttributes`: the summary is first in the form, it lists the problems in the form's order, and a problem without a matching wrapper is listed too with its message. On a success with a `successPage` it keeps the button disabled and the id while leaving, resetting both on `pageshow` when `persisted` is true, so a double click doesn't send twice. For `400`, `404` and `413` it shows `FormMessages.CannotSend`; for `429`, `503` or a network failure it shows `TryAgain`. It puts a success message in the form's place or goes to `successPage`. Problems are looked up as the answer's own keys only, so an input named `constructor`, `toString` or another `Object.prototype` member is shown only when the CMS sent a problem for it.

### Razor

`Aronia.Forms.Razor` is added with `cms.AddRazorForms()`, which also calls `cms.AddForms()` when needed, registers the package's component views through `AddComponentViews`, and maps the site's two addresses:

- `POST /__aronia/form` (in `FormEndpoint`).
- `GET /__aronia/forms.js` (one cached file with a hash in its address).

A page template includes the form's reference and draws it:

```razor
@attribute [Include(nameof(LandingPage.Form))]
<FormView Value="Entry.Form" />
```

`FormView` takes a `Ref<FormEntry>?`. A form that isn't live draws nothing. A form drawn on a host that isn't the site's own still accepts its own posts, as long as the host draws the page.

A site's own input record gets a view by inheriting `FormInputView<T>`, where `T` is its `IFormInput` record. `FormInputView<T>` gives the form context, ids, names, the answer and the error. A site's view for a built-in input type replaces the package's.

A site replaces the whole form with `FormView.ChildContent`, a `RenderFragment<FormContext>?`, drawn inside the same cascading `FormContext` as the built-in markup, so the package's input views work inside it too. `FormContext` gives everything the built-in markup reads: `FormId`, `Instance`, `Locale`, `Page`, `Preview`, `Sent` and `SentMessage`, `Notice` and `TryAgainText`, `Problems` in the form's order (each a `FormProblem` class with an internal constructor and read-only properties), `Answers` and `AnswerOf`, `ProblemOf(key)`, `Inputs` (the form's inputs in order), `Fields` (every input with its view, its wrapper and its error text), `HiddenFields`, `IdOf`, `NameOf`, `ErrorIdOf`, `HelpIdOf`, `LabelOf`, `SummaryId`, `FieldAttributes(key)` (the wrapper's `data-aronia-input`, `data-aronia-label` and `data-aronia-error-id`), `ErrorSummaryText`, `CannotSendText`, `RequiredText`, `PreviewText`, `SubmitText`, `Endpoint`, `ScriptUrl`, `FormAttributes` (the attributes the script reads) and `Honeypot` (the hidden honeypot markup, out of the way of screen readers, keyboards and password managers).

- With the CMS in the same host, the endpoint calls `FormSubmissions.SubmitAsync` directly. It takes the `forms` rate limit after the same-origin check and before reading the body, with the visitor's network from the connection and a shared key for the site. When that limit refuses a plain post, the post is counted against the `query` policy as a page view is: if that allows it, the body is read within 256 KiB and the posted page is drawn again with `429` and the answers kept; if not, it gets a bare `429`. A JSON post is refused without its body being read.
- On a site-only host (`Aronia:Roles=site`) it forwards to the CMS's `/api/authoring/v1/forms/submit` with a service token whose scope is `forms:submit`, waits at most ten seconds, and sends the visitor's address and groups in `Aronia-Visitor-Address` and `Aronia-Visitor-Groups`. Configure it with `Aronia:Forms:Forward:Url`, `:Token` and optional `:Timeout` (default and maximum 10 seconds), or `cms.AddRazorForms(options => options.Forward.Url = ...)` (`RazorFormsOptions.Forward`, as statistics has `Forward`). A site-only host without these settings is warned at startup, naming both settings.
- A post to a page that isn't an entry's page (an app page, a page endpoint, a moved page or a 404) draws the form alone in the site's document with the form's title as the document title and an `h1`, the status, errors and answers, using `RenderPath` as the page's address. A post never runs a page endpoint. A form the layout draws (header or footer) is drawn once in the answer, with unique ids.
- On a site-only host every post, plain or JSON, is counted against the `query` policy as a page view before its body is read, and refused with `429` when that limit is reached.
- When a view throws while a page is drawn again after a post, the log holds the exception's type and stack trace without its message, in every environment, and framework logging or tracing does not get the message either.
- A Razor site with `AddForms()` and no `AddRazorForms()` is warned at startup, naming `Aronia.Forms.Razor`.
- In a preview the form says so (`FormMessages.Preview`), checks every answer and stores and sends nothing.

### TanStack Start and React

`@aronia-cms/forms` is the shared implementation. Its root entry is framework-free: the body reader, the same-origin rule, the sent cookie and query parameter, the visitor messages, `createFormEndpoint` and the send-in-place script (`enhanceForms`, which the Razor package builds its `forms.js` from too). The React entry is `@aronia-cms/forms/react`; `@aronia-cms/tanstack-start` mounts the endpoint and re-exports `Form`.

- `aroniaHandler({ forms: { visitorAddress } })` mounts `POST /__aronia/form`. `visitorAddress(request)` has no default and returns the visitor's address from the site's own request, after whatever proxy the site trusts; it is sent in `Aronia-Visitor-Address`, never taken from a header the visitor sent. The service token is `forms.token` or `ARONIA_FORMS_TOKEN` (scope `forms:submit`); the site is `forms.site`, else the handler's `site`, else `main` (in preview the session's site). Visitor groups come from the handler's `visitor` hook in `Aronia-Visitor-Groups` (`signedIn` for an empty list), never in preview.
- Every answer is `no-store` with `X-Content-Type-Options: nosniff` and `Referrer-Policy: strict-origin-when-cross-origin`, including a page drawn again. Anything but `POST` is `405` with `Allow: POST`; another origin is `403`; a media type that is neither JSON nor, for a plain form, `application/x-www-form-urlencoded` is `415`; a body over 256 KiB is `413`; a malformed body is `400`; a page that isn't a same-site path is `400`. A page drawn again has its configured tag header (default `Cache-Tag`) and `X-Aronia-Cache` removed, and keeps `Retry-After` on every way out. `tests/fixtures/forms` runs against this code in `packages/forms/test/fixtures.test.ts` and `test/endpoint.test.ts`.
- The site forwards to the CMS's `/api/authoring/v1/forms/submit` and waits at most ten seconds. **The trial: TanStack Start can draw the posted page again with status `422`.** The handler runs the app's request handler for a `GET` of the posted page with the form's post kept in the request's scope (`currentFormPost()`), so the page's loaders render the form with the errors, the answers and the summary. That render is not read from or put into the page cache, its answer is `no-store`, and it has no cache tag. A script in it gives the browser the page's own address before the router starts, since the router would draw its not-found page at `/__aronia/form`; the script's hash is in the page's policy. `429` and `503` draw the page again with the try-again notice and the kept answers the same way. A page that can't be read (the CMS is stopped) answers with the site's own `503` page; a post with JavaScript keeps the answers in the open form either way.
- The sent message after a plain post's `303` shows only when the request has both the `aronia_form_sent` cookie of that form and its copy and the `aronia_form` query parameter. A request with that cookie or parameter never reads from or fills the page cache and is `no-store`.
- A page's loader reads a form's post state (kept answers, problems, notice, sent, which knows its `instance`) with `formStateOf(formId, instance)` from a server function in `@aronia-cms/tanstack-start/server`, and draws the form with `<Form value={form} locale={…} page={…} instance={…} preview={…} state={…} />` (`@aronia-cms/forms/react`, also re-exported by `@aronia-cms/tanstack-start`). Loaders that run again in the browser have no state, so a later `null` for the same form, copy, page and language keeps the one before; another of these starts the form anew. `value` is the form read whole: a reference stub, a draft or `null` draws nothing. `components` replaces the markup of one input's type; `children` replaces the whole form, as a node or a function of the `FormContext` (which includes the ready honeypot and the framework-free `FormDataContext`).
- The markup is the Razor view's: the same classes, ids, labels, required indicators, `aria-describedby`, `aria-invalid`, honeypot and error summary with `tabindex="-1"` and `autofocus`.
- How a JavaScript front end gets a site's own message texts: English and Norwegian are built in (`FormMessages`), and a site passes other languages or changed texts as `messages` by locale to `<Form>` and to the handler's `forms.messages`, or a function of the locale. A locale with none falls back to English. The built-in texts are the same as `Aronia.Forms.FormMessages`, held by `tests/fixtures/forms/messages.json`.
- In preview the form shows `FormMessages.Preview`, the handler sends the preview token the site resolved from its cookie, and the CMS checks every answer and stores and sends nothing. When the preview can't be checked, the post is not sent on and answers `503`.

### Astro

Astro sites draw a form with the forms package's `<Form>` component and mount the endpoint with the middleware's `forms` option. `value` is the form entry read whole; a reference stub, a draft or `null` draws nothing. `instance` says which copy of the form on the page it is: `0` when left out, `1`, ...; in development two copies of one form with the same instance warn in the console, naming the form and the instance. `components` replaces one input's markup by type (`{ formEmailInput: MyEmailInput }`, which gets `field` and `context`); `form` replaces the whole form with an Astro component that gets `context`; `messages` adds languages or changes texts, and `class` adds a class to the wrapper. The markup is the React and Razor markup: the same classes, ids, labels, required indicators, `aria-describedby`, `aria-invalid`, honeypot and error summary with `tabindex="-1"` and `autofocus`. A form that isn't live draws nothing.

The site is `forms.site`, else the middleware's `site`, else `main`; in preview it is the preview's site. The visitor's address is Astro's `clientAddress`, sent in `Aronia-Visitor-Address` for the rate limit and a spam check only, never a request header. Visitor groups come from the middleware's `visitor` hook (`signedIn` for an empty list), never in preview. The service token is `forms.token` or `ARONIA_FORMS_TOKEN` (scope `forms:submit`), the wait for the CMS is at most ten seconds, `forms.messages` adds visitor messages and `forms.path` moves the address from `/__aronia/form`.

**The trial: Astro can draw the posted page again with status `422`.** A plain post with problems is answered with the posted page's HTML and status `422`; `429` and `503` likewise with the try-again notice and the kept answers. The answer is `no-store`, has the protective headers, `Retry-After` on `429`, and no cache tag. A page that can't be drawn (one that is prerendered, fails or is gone) answers the status with an empty body. A posted page that rewrites to another address keeps the post's state, and so does the sent message after a `303`. The posted page is rendered as a `GET` through the site's whole middleware chain, with the post's state for the posted form and copy, and it is never read from or put into the page cache. Astro has no public way to tell a page route from an endpoint before rendering, so an endpoint at a posted page address runs as a `GET` of that address, never as a `POST` to the forms address; a page's own effects on `GET` are the site's responsibility. With JavaScript, the form's external script puts the posted page's address back in the browser when it is still the forms address; there is no inline script. Without JavaScript the browser's address stays the forms address.

A request with the sent cookie or the `aronia_form` query parameter is never read from or put into the page cache, is `no-store`, and carries no cache tag; it shows the sent message only when both the cookie of that form and copy and the parameter are present. An ordinary page with a form stays cacheable.

Behind a proxy that ends TLS, the site's public host is in Astro's `security.allowedDomains`, the proxy sends `X-Forwarded-Proto: https` (and `X-Forwarded-Host` when it overwrites the host), and the adapter option `publicOrigins` lists the public origin when the request URL is an internal address; Astro's own origin check stays on and refuses a plain form post without `Sec-Fetch-Site` otherwise.
