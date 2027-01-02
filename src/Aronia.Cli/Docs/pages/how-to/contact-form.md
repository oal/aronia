# Add a contact form

Let editors build forms in the admin, render them on Razor, TanStack Start, or Astro sites, and manage submissions.

> **At a glance**
>
> Editors build forms in the admin. Razor pages render them with `<FormView>`, and TanStack Start or Astro pages use `<Form>` from `@aronia-cms/forms`. All three work with or without JavaScript.
>
> - Create a form in the admin or directly from a page (forms created from a page inherit its languages).
> - Submissions appear under **Forms** in the admin. No built-in role can read them, so [grant `forms.readSubmissions`](/docs/how-to/contact-form#6-give-someone-access-to-the-submissions).
> - [Email notifications](/docs/how-to/contact-form#7-send-submissions-by-email) are optional and require an SMTP server.
> - Behind a reverse proxy, make sure the visitor's address reaches the site. Use `Aronia:ForwardedHeaders` on Razor, `visitorAddress` on TanStack Start, and the adapter's proxy trust with `security.allowedDomains` on Astro. Otherwise all visitors share one limit on how often they can post.

Add editor-built forms to a Razor, TanStack Start, or Astro site, render them on pages, and grant team members access to submissions.

For how forms work and how submissions are stored, see [Forms](/docs/topics/forms).

> **Note: Version**
>
> Forms require Aronia 0.1.0-preview.26 or later. Razor sites render them with `Aronia.Forms.Razor`. TanStack Start and Astro sites render them with `@aronia-cms/forms` (Astro support starts in 0.1.0-preview.27).

## 1\. Create the form

In a new project, the **Form** content type appears once you add the forms package ([steps 2 to 4](/docs/how-to/contact-form#2-add-the-packages)).

In the admin, create a **Form** entry. Give it a title and add inputs using the **Add** button (when a list allows multiple input types, **Add** opens a menu of types). Every input except rich text requires a label, and choice inputs require at least one option. A form must include at least one input that accepts an answer, so rich text alone is not valid. Enter the submit button label, then write a confirmation message or pick a success page on the same site.

### Create the form from the page

You can create a form directly from the page that uses it. Open the page in the admin, click **Choose…** on its form field, and select **Create new…**.

Because the field has `[RequiresTargetLanguage]`, the new form inherits all of the page's languages. Aronia creates the language you are currently editing first and adds the rest empty, noting the languages in the dialog (for example, "Languages: English and Norwegian Bokmål.").

Fill in the form and click **Done** to select it. If a language cannot be added, the dialog names it and creates the form without that language. You can add it later from the form's language menu.

When you create a form on its own, the admin offers a language picker only if the site has multiple languages and a `[RequiresTargetLanguage]` field can reference forms. It preselects the Form list's active language filter, or the site's default language. Select at least one language.

### Languages of a form

With `[RequiresTargetLanguage]` on the page's form field, publishing fails if the form lacks the page's language. The publish dialog displays "Missing language" and names the form and language (for example, "Contact form doesn't have content in Norwegian Bokmål yet.").

The dialog shows the hint "Add the language, then publish." next to a button such as **Add Norwegian Bokmål to Contact form**. Clicking it adds the language to the form in the same layer (shared draft or changeset) and lets you open the form there. If you lack permission to edit the form in that language, the dialog explains why and hides the button.

A form that has the language but is not live (for instance, because its publish window ended) does not block the page. The page publishes and renders no form. Fallback languages do not count, so the form needs a variant in the page's own language.

Open the page, pick the form in its form field, and publish both the form and the page.

## 2\. Add the packages

`Aronia.Forms` provides the content types, submission storage, inbox, and email delivery for every front end. In a template project, add it to `Directory.Packages.props`:

```xml
<PackageVersion Include="Aronia.Forms" Version="$(AroniaVersion)" />
```

Reference it in your model project:

```xml
<PackageReference Include="Aronia.Forms" />
```

Then add the package that renders forms on your front end. Match the version of your other Aronia packages.

> **Razor**
>
> `Aronia.Forms.Razor` renders forms on Razor sites and handles posts. Add it to `Directory.Packages.props`:
>
> ```xml
> <PackageVersion Include="Aronia.Forms.Razor" Version="$(AroniaVersion)" />
> ```
>
> Reference it in the host project:
>
> ```xml
> <PackageReference Include="Aronia.Forms.Razor" />
> ```

> **TanStack Start and Astro**
>
> TanStack Start and Astro front ends render forms with `@aronia-cms/forms`. Install it in the front-end project (the template already includes the framework adapter and `@aronia-cms/client`):
>
> ```sh
> npm install @aronia-cms/forms
> ```
>
> TanStack Start and Astro sites forward submissions to the CMS using a service token with the `forms:submit` scope. Set it as `ARONIA_FORMS_TOKEN` in the front end's environment:
>
> ```sh
> dotnet aronia login --admin --env production
> dotnet aronia op tokens.create kind=service name="Website forms" scopes='["forms:submit"]' --env production
> ```
>
> The token secret is displayed once. Keep it on the server.

## 3\. Add forms to the content model

Include `IFormInput` on your content model class (`StarterModel` in template projects) and add a form reference field to a page type:

```csharp
using Aronia;
using Aronia.Forms;

[ContentModel(Include = typeof(IFormInput))]
public sealed partial class SiteModel : IContentModel;

[Page("contactPage"), Localized]
public sealed partial record ContactPage : IPage<ContactPage>
{
    [Title]
    public required string Heading { get; init; }

    [RequiresTargetLanguage]
    public Ref<FormEntry>? Form { get; init; }
}
```

`[RequiresTargetLanguage]` prevents publishing the page in a language the form does not have. The page can still publish while the form is unpublished, in which case it renders no form. Because forms belong to a single site, the page and form must be in the same site.

TypeScript types (`FormEntry`, `Locale`, and so on) are generated by `dotnet aronia codegen`. `aronia dev` runs codegen automatically whenever the model changes.

## 4\. Add forms to the host

The host creates the submission tables automatically at startup on both PostgreSQL and SQLite.

> **Razor**
>
> On a Razor site, call `AddRazorForms()` in `Program.cs` (this registers both `Aronia.Forms` and `Aronia.Forms.Razor`):
>
> ```csharp
> using Aronia.Forms.Razor;
>
> builder.AddAronia(cms => cms
>     .UsePostgres(connectionString)
>     .AddContentModel<SiteModel>()
>     .AddSite<MainSite>()
>     .AddRazorForms()
>     .AddAdmin()
>     .AddRazorSite<App>());
> ```

> **TanStack Start and Astro**
>
> On a host serving TanStack Start or Astro, call `AddForms()` instead:
>
> ```csharp
> using Aronia.Forms;
>
> builder.AddAronia(cms => cms
>     .UsePostgres(connectionString)
>     .AddContentModel<SiteModel>()
>     .AddSite<MainSite>()
>     .AddForms()
>     .AddAdmin());
> ```

Built-in form messages are provided in English and Norwegian. For other languages, see [Add messages in another language](/docs/how-to/customize-forms#add-messages-in-another-language).

## 5\. Draw the form

Pages with forms remain cacheable. Forms work without JavaScript, and a small progressive-enhancement script submits them in place without a full page reload.

Forms ship unstyled on every front end, with CSS classes on each element. To replace an input's or a form's markup, style the classes, put several forms on a page, or change the messages, see [Change how a form looks](/docs/how-to/customize-forms).

> **Warning: Name your proxy**
>
> Outside development, the host allows 10 posts per minute per visitor network by default (one IPv4 address or one IPv6 `/64`). Behind a reverse proxy, every visitor shares the proxy's IP unless the site trusts the proxy. On Razor, configure [`Aronia:ForwardedHeaders`](/docs/how-to/deploy). On TanStack Start, return the client IP from `visitorAddress` using `getRequestIP()`. On Astro, `clientAddress` requires adapter proxy trust and your public host in `security.allowedDomains` (see the Astro step below).

> **Razor**
>
> Add `@using Aronia.Forms.Razor` to `_Imports.razor`. Include the form reference on your page template and render it with `FormView`:
>
> ```razor
> @inherits PageTemplate<ContactPage>
> @attribute [Include(nameof(ContactPage.Form))]
>
> <PageHead Title="@Entry.Heading" />
> <h1>@Entry.Heading</h1>
> <FormView Value="Entry.Form" />
> ```

> **TanStack Start**
>
> 1. In `src/server.ts`, mount `POST /__aronia/form` through `aroniaHandler`:
>
>    ```ts
>    import handler, { createServerEntry } from "@tanstack/react-start/server-entry";
>    import { getRequestIP } from "@tanstack/react-start/server";
>    import { aroniaHandler } from "@aronia-cms/tanstack-start/server";
>
>    const aronia = aroniaHandler({
>      forms: {
>        // Visitor IP for rate limiting only, resolved after trusted proxies.
>        visitorAddress: (request) => getRequestIP() ?? null,
>      },
>    });
>
>    export default createServerEntry({ fetch: (request) => aronia(request, (r) => handler.fetch(r)) });
>    ```
>
>    `visitorAddress` has no default. Return the client IP resolved after trusted proxies, never a raw visitor-supplied header. The endpoint uses it only for rate limiting and spam checks.
>
>    The handler reads the `forms:submit` token from `forms.token` or `ARONIA_FORMS_TOKEN`, the CMS URL from the handler's `baseUrl` or `ARONIA_URL`, and the site from `forms.site`, the handler's `site`, or `main` (preview requests use the preview's site). You can also set `forms.messages`, `forms.timeoutMs`, and `forms.path`. Without `forms`, no forms endpoint is mounted.
> 2. Load the full form entry and its post state in server functions, for example in `src/server/forms.ts`:
>
>    ```ts
>    import { isAroniaError } from "@aronia-cms/client";
>    import { formStateOf, withRequest, type FormState } from "@aronia-cms/tanstack-start/server";
>    import { createServerFn } from "@tanstack/react-start";
>    import { schema, type FormEntry, type Locale } from "../aronia.gen";
>    import { cms } from "./cms";
>
>    const isLocale = (value: unknown): value is Locale =>
>      typeof value === "string" && (schema.sites.main.locales as readonly string[]).includes(value);
>
>    export const loadForm = createServerFn({ method: "GET" })
>      .validator((input: unknown): { id: string; locale: Locale } => {
>        const { id, locale } = (input ?? {}) as { id?: unknown; locale?: unknown };
>        if (typeof id !== "string" || !isLocale(locale)) {
>          throw new TypeError("loadForm needs a form id and a locale.");
>        }
>        return { id, locale };
>      })
>      .handler(({ data }): Promise<FormEntry | null> =>
>        withRequest(cms, async (client) => {
>          try {
>            const form = await client.entry(data.id, { type: "form", locale: data.locale });
>            return form.locale === data.locale ? form : null;
>          } catch (error) {
>            if (isAroniaError(error, "not_found")) return null;
>            throw error;
>          }
>        }),
>      );
>
>    export const readFormState = createServerFn({ method: "GET" })
>      .validator((input: unknown): { formId: string; instance: string } => {
>        const { formId, instance } = (input ?? {}) as { formId?: unknown; instance?: unknown };
>        if (typeof formId !== "string" || typeof instance !== "string") {
>          throw new TypeError("readFormState needs a form id and an instance.");
>        }
>        return { formId, instance };
>      })
>      .handler(({ data }): FormState | null => formStateOf(data.formId, data.instance));
>    ```
>
>    `loadForm` fetches the form in the page's language and returns `null` if it is not published in that language, so nothing renders. `readFormState` retrieves post-submission state, including preserved answers, validation errors, the retry notice, and the confirmation message.
> 3. In your route loader, read the form reference from the page, then load the form and its state:
>
>    ```tsx
>    // src/routes/$.tsx
>    import { loadForm, readFormState } from "../server/forms";
>
>    const formRef = page.entry.type === "contactPage" ? page.entry.fields.form : null;
>    const instance = "0";
>    const form = formRef ? await loadForm({ data: { id: formRef.id, locale: page.entry.locale } }) : null;
>    const state = form ? await readFormState({ data: { formId: form.id, instance } }) : null;
>    ```
> 4. Render the form with `<Form>` from `@aronia-cms/forms/react` (also re-exported by `@aronia-cms/tanstack-start`):
>
>    ```tsx
>    import { Form } from "@aronia-cms/forms/react";
>
>    <Form
>      value={form}
>      locale={entry.locale}
>      page={page.route.path}
>      instance={instance}
>      preview={preview !== null}
>      state={state}
>    />
>    ```
>
>    `value` must be the full form entry; a reference stub, draft, or `null` renders nothing. `page` is the return path for non-JavaScript posts. By default, `locale` uses the form entry's locale, `page` is `/`, `instance` is `0`, and `preview` is `false`.

> **Astro**
>
> 1. In `src/middleware.ts`, pass `forms` to `aroniaMiddleware`:
>
>    ```ts
>    import { aroniaMiddleware } from "@aronia-cms/astro";
>    import { cms } from "./cms";
>
>    export const onRequest = aroniaMiddleware(cms, {
>      forms: {},
>    });
>    ```
>
>    Passing `forms: {}` mounts `POST /__aronia/form` with default settings. It reads the `forms:submit` token from `ARONIA_FORMS_TOKEN`, the CMS URL from the middleware or client `baseUrl` (`ARONIA_URL` in the starter), and the site from the middleware's `site` or `main` (preview requests use the preview's site). The visitor IP comes from Astro's `clientAddress`, never a raw request header. Override defaults with `forms.token`, `forms.site`, `forms.messages`, `forms.timeoutMs`, and `forms.path`. Without `forms`, no forms endpoint is mounted.
> 2. In your catch-all page, select the full form entry and render `<Form>` from `@aronia-cms/forms/astro`:
>
>    ```astro
>    ---
>    import Form from "@aronia-cms/forms/astro";
>    import { resolvePage } from "@aronia-cms/astro";
>
>    const result = await resolvePage(Astro, { select: { "*": true, form: { "*": true } } });
>    if (result.kind !== "page") return result.response;
>    const { page, preview } = result;
>    const form = page.entry.type === "contactPage" && page.entry.fields.form?.locale === page.entry.locale
>      ? page.entry.fields.form
>      : null;
>    ---
>
>    <Form value={form} locale={page.entry.locale} page={Astro.url.pathname} preview={preview !== null} />
>    ```
>
>    `value` must be the full form entry; a reference stub, draft, or `null` renders nothing. Verify that the form's locale matches the page's locale because fallbacks do not count. `<Form>` reads post state directly from the request, including the confirmation state after a non-JavaScript post. If you want to pass state manually, call `formStateOf(Astro.request, formId, instance)` from `@aronia-cms/astro` or `@aronia-cms/forms/server` and pass it as `state`.
>
> Leave Astro's `security.checkOrigin` enabled. Behind a TLS-terminating proxy, add the site's public host to `security.allowedDomains` and configure the proxy to send `X-Forwarded-Proto: https` (plus `X-Forwarded-Host` if it rewrites the host). Without the host listed, Astro rejects plain form posts that lack `Sec-Fetch-Site` before the middleware runs. Astro also trusts `X-Forwarded-For` for `clientAddress` only for hosts in `allowedDomains`.
>
> ```js
> // astro.config.mjs
> import { defineConfig } from "astro/config";
>
> export default defineConfig({
>   output: "server",
>   security: {
>     allowedDomains: [{ hostname: "www.example.com", protocol: "https" }],
>   },
> });
> ```
>
> The Astro starter populates `allowedDomains` from `ARONIA_ALLOWED_HOSTS`.
>
> Astro has no public API to distinguish a page route from an endpoint before rendering. If a form posts from an endpoint URL and fails validation without JavaScript, Astro re-runs that URL as a `GET` request rather than `POST /__aronia/form`. Place forms on page routes, or ensure `GET` on the endpoint has no side effects.
>
> Always render form pages on demand. A prerendered page cannot re-render with state, so without JavaScript a failed post returns an empty `422` response and a successful post shows no confirmation message.

### The page after sending

After a valid submission, visitors see the editor's confirmation message in place of the form, or are redirected to the chosen success page.

- **With JavaScript:** The script posts JSON in place, then swaps in the confirmation message or navigates to the success page.
- **Without JavaScript:** The browser submits a standard form post. The server responds with `303` to the success page, or `303` back to the form's page with the `aronia_form` query parameter and a one-minute `aronia_form_sent` cookie. The confirmation message renders only when both the matching cookie and query parameter are present. Requests carrying either bypass the page cache with `no-store`.
- **Reading sent state:** On TanStack Start, your loader reads it with `formStateOf(formId, instance)`. On Astro, `<Form>` reads it from the request automatically.

Normal form pages remain cacheable; only the submission response and the resulting confirmation render are uncached.

On Astro, a non-JavaScript post with validation errors leaves the browser URL at `/__aronia/form`. With JavaScript enabled, the component script restores the page URL (Astro bundles this script with no inline script required).

### Error messages

The server validates every answer against the currently published form. If any field fails, errors appear beside the inputs with the visitor's answers preserved, and nothing is stored. Rate limits or an unreachable CMS show the retry notice while keeping the visitor's answers.

- **With JavaScript:** A `422` response renders a focused error summary above the inputs, places each error beside its field, and keeps entered values. A `400`, `404`, or `413` response (malformed post, deleted form, or payload over 256 KiB) shows a message that the form could not be sent.
- **Without JavaScript (`422`):** The server re-renders the page with status `422`, the error summary, field errors, and preserved answers. On TanStack Start and Astro, this render is `no-store`.
- **Without JavaScript (other errors):** A `400`, `415`, `404`, or `413` returns a bare status response with no page. A `429` or `503` re-renders the page with the retry notice and preserved answers (or returns the bare status if the page cannot render). On Razor, a `429` re-render counts against the `query` rate limit, so hitting that limit also returns a bare `429`.

English and Norwegian messages are built in. To add another language or customize text, see [Add messages in another language](/docs/how-to/customize-forms#add-messages-in-another-language).

## 6\. Give someone access to the submissions

No built-in role can read submissions, including `admin`. Add `forms.readSubmissions` to a role in your host configuration:

```json
{
  "Aronia": {
    "Access": {
      "Roles": {
        "admin": ["*", "forms.readSubmissions"],
        "formsReader": ["content.read", "forms.readSubmissions"]
      }
    }
  }
}
```

Adding the permission to `admin` lets administrators grant it to others, because a user can only grant permissions they hold. If administrators should not read submissions, omit the `admin` line and [assign `formsReader` in configuration](/docs/ref/permissions#grants) instead.

Restart the host, then assign `formsReader` under **People** in the admin to anyone who handles submissions. It can be combined with other roles such as `editor`.

`forms.readSubmissions` covers reading, exporting, and deleting submissions, as well as managing email recipients. In local development, the local developer account already has it.

## 7\. Send submissions by email

Email notifications are optional. Submissions always appear in the admin under **Forms**.

Configure an SMTP server for the host (see [Email](/docs/ref/configuration#email-aronia-email) for all options):

```text
Aronia__Email__From=Example <no-reply@example.com>
Aronia__Email__Smtp__Host=smtp.example.com
Aronia__Email__Smtp__UserName=...
Aronia__Email__Smtp__Password=...
Aronia__Admin__Origin=https://cms.example.com
```

`Aronia:Admin:Origin` sets the base URL for the inbox link in notification emails.

Open **Forms** in the admin, select the form, and enter recipient email addresses under **Recipients**, one per line.

Notification emails include the visitor's answers by default. To send only a link to the inbox, set `Aronia__Forms__EmailLinkOnly=true`.

## Check that it works

1. Open the page and submit the form with a required field blank. Verify that an error appears beside the field and other entered answers stay intact.
2. Fill in the required fields and submit. Verify that the confirmation message appears or the browser navigates to your success page.
3. Open **Forms** in the admin and select the form. Your submission appears at the top of the inbox.

If the page renders no form, confirm that the form is published in the page's language.

## On site-only hosts

A [site-only host](/docs/how-to/site-only-hosts) forwards submissions to the CMS host over HTTP. Create a service token scoped solely to `forms:submit` (the commands are under [Add the packages](/docs/how-to/contact-form#2-add-the-packages)).

Configure the CMS host URL and token on the site-only host:

```text
Aronia__Forms__Forward__Url=https://cms.example.com
Aronia__Forms__Forward__Token=ars_...
```

If either setting is missing, the site-only host logs a startup warning and visitors see a retry notice. A CMS host refuses to start if these forwarding settings are configured.

## Next steps

- [Change how a form looks](/docs/how-to/customize-forms)
- [Add your own form input](/docs/how-to/form-input)
- [Pass form submissions on to another system](/docs/how-to/form-submissions)

Source: https://getaronia.com/docs/how-to/contact-form
