# Change how a form looks

Override input or form markup, style forms with CSS, render multiple forms on one page, and translate form messages.

> **At a glance**
>
> Forms ship unstyled on every front end with predictable CSS classes and replaceable views, so you can customize markup without changing form definitions or submission handling.
>
> - Replace a single input's [markup](/docs/how-to/customize-forms#replace-one-input-s-markup) with `FormInputView<T>` in Razor, or the `components` map in TanStack Start and Astro.
> - Replace the [whole form's markup](/docs/how-to/customize-forms#replace-the-whole-form-s-markup) to customize the error summary, retry notice, and confirmation message, while keeping the hidden fields and honeypot intact.
> - Style the [CSS classes](/docs/how-to/customize-forms#style-the-form) emitted by every front end, or [put several forms or copies on a page](/docs/how-to/customize-forms#put-several-forms-or-copies-on-a-page) with distinct instance IDs.
> - Add [messages in another language](/docs/how-to/customize-forms#add-messages-in-another-language), or override the built-in English and Norwegian text, with `AddMessages` in Razor or `messages` in TanStack Start and Astro.

Replace the markup of one input or an entire form, style the CSS classes Aronia renders, put several forms or copies on a page, and add form messages in another language. You need a working form using the default components first (see [Add a contact form](/docs/how-to/contact-form)). For how forms work, see [Forms](/docs/topics/forms). For the package API, see [Forms package](/docs/ref/js/forms).

## Replace one input's markup

To customize a single input's markup, replace the built-in view or component for that input type. The form still renders the error message below the input.

> **Razor**
>
> Create a view inheriting from `FormInputView<T>` for that input type. It overrides the built-in view automatically:
>
> ```razor
> @inherits FormInputView<EmailInput>
> @using Aronia.Forms
> <label for="@InputId">@Value.Label</label>
> <input type="email" id="@InputId" name="@InputName" value="@Text" autocomplete="email"
>        required="@Value.Required" @attributes="Aria" />
> ```

> **TanStack Start**
>
> Pass a component map via `components`. Each component receives `field` and `context`, and `<Form>` renders the error message below it:
>
> ```tsx
> // src/components/EmailInput.tsx
> import type { FormInputComponentProps } from "@aronia-cms/forms/react";
>
> export function EmailInput({ field }: FormInputComponentProps) {
>   return (
>     <>
>       <label htmlFor={field.id}>{field.label}</label>
>       {field.helpText !== null && field.helpId !== null ? (
>         <p id={field.helpId} className="aronia-form-help">{field.helpText}</p>
>       ) : null}
>       <input
>         type="email"
>         id={field.id}
>         name={field.name}
>         defaultValue={field.text}
>         required={field.required}
>         autoComplete="email"
>         aria-invalid={field.invalid ?? undefined}
>         aria-describedby={field.describedBy ?? undefined}
>       />
>     </>
>   );
> }
> ```
>
> ```tsx
> <Form value={form} locale={entry.locale} page={page.route.path} state={state} components={{ formEmailInput: EmailInput }} />
> ```

> **Astro**
>
> Pass an Astro component via `components`. It receives `field` and `context`, and `<Form>` renders the error text below it:
>
> ```astro
> ---
> // src/components/EmailInput.astro
> import type { FormContext, FormField } from "@aronia-cms/forms";
>
> interface Props {
>   field: FormField;
>   context: FormContext;
> }
>
> const { field } = Astro.props;
> ---
> <label for={field.id}>{field.label}</label>
> {field.helpText !== null && field.helpId !== null && (
>   <p id={field.helpId} class="aronia-form-help">{field.helpText}</p>
> )}
> <input
>   id={field.id}
>   name={field.name}
>   type="email"
>   value={field.text}
>   required={field.required}
>   aria-invalid={field.invalid ?? undefined}
>   aria-describedby={field.describedBy ?? undefined}
> />
> ```
>
> ```astro
> <Form
>   value={form}
>   locale={page.entry.locale}
>   page={Astro.url.pathname}
>   preview={preview !== null}
>   components={{ formEmailInput: EmailInput }}
> />
> ```

For a new input type of your own, see [Add your own form input](/docs/how-to/form-input).

## Replace the whole form's markup

To customize the markup around the inputs, replace the form itself. Your markup must still render the hidden fields and the honeypot, as well as the error summary, field errors, retry notice, and confirmation message.

> **Razor**
>
> Pass child content to `FormView`. `form.Fields` renders all inputs with their labels and errors:
>
> ```razor
> <FormView Value="Entry.Form" Context="form">
>     @if (form.Sent)
>     {
>         <p role="status">@form.SentMessage</p>
>     }
>     else
>     {
>         <form @attributes="form.FormAttributes">
>             @foreach (var (name, value) in form.HiddenFields)
>             {
>                 <input type="hidden" name="@name" value="@value" />
>             }
>             @form.Honeypot
>             @if (form.Notice)
>             {
>                 <p role="alert">@form.TryAgainText</p>
>             }
>             @if (form.Problems.Count > 0)
>             {
>                 <p role="alert">@form.ErrorSummaryText</p>
>             }
>             @form.Fields
>             <button>@form.SubmitText</button>
>         </form>
>         <script type="module" src="@form.ScriptUrl"></script>
>     }
> </FormView>
> ```
>
> Keep both the hidden fields and the honeypot. The endpoint uses the hidden fields to identify the form and the honeypot to catch spam.

> **TanStack Start**
>
> Pass `children` as a render function receiving `context`. Your custom renderer must render the error summary, field errors, retry notice, and confirmation message using `context.problems`, `context.problemOf(key)`, `context.notice`, `context.sent`, and `context.sentMessage`:
>
> ```tsx
> <Form value={form} locale={entry.locale} page={page.route.path} state={state}>
>   {(context) => (
>     context.sent ? (
>       <p className="aronia-form-sent" role="status" tabIndex={-1} autoFocus>{context.sentMessage}</p>
>     ) : (
>       <form {...context.formAttributes}>
>         {context.hiddenFields.map((hidden) => (
>           <input key={hidden.name} type="hidden" name={hidden.name} value={hidden.value} />
>         ))}
>         {context.honeypot}
>         {context.notice ? (
>           <p className="aronia-form-notice" role="alert" tabIndex={-1} autoFocus>{context.tryAgainText}</p>
>         ) : null}
>         {context.problems.length > 0 ? (
>           <div id={context.summaryId} className="aronia-form-errors" role="alert" tabIndex={-1} autoFocus>
>             <p>{context.errorSummaryText}</p>
>             <ul>
>               {context.problems.map((problem) => (
>                 <li key={problem.key}>
>                   <a href={`#${problem.inputId}`}>{problem.message}</a>
>                 </li>
>               ))}
>             </ul>
>           </div>
>         ) : null}
>         <div {...context.fieldAttributes("email")}>
>           <label htmlFor={context.idOf("email")}>{context.labelOf("email")}</label>
>           <input
>             id={context.idOf("email")}
>             name={context.nameOf("email")}
>             type="email"
>             defaultValue={context.answerOf("email")[0] ?? ""}
>             aria-invalid={context.problemOf("email") === null ? undefined : "true"}
>             aria-describedby={context.problemOf("email") === null ? undefined : context.errorIdOf("email")}
>           />
>           {context.problemOf("email") !== null ? (
>             <p id={context.errorIdOf("email")} className="aronia-form-error">{context.problemOf("email")}</p>
>           ) : null}
>         </div>
>         <button type="submit">{context.submitText}</button>
>       </form>
>     )
>   )}
> </Form>
> ```
>
> Keep `context.formAttributes`, the hidden fields, and `context.honeypot` so the enhancement script works. Use `renderRichText` to customize rich text inputs and `messages` to override visitor messages.

> **Astro**
>
> Pass an Astro component via `form` that accepts `context`. Your component must render the error summary, field errors, retry notice, and confirmation message from `context.problems`, `context.problemOf(key)`, `context.notice`, `context.sent`, and `context.sentMessage`:
>
> ```astro
> ---
> // src/components/ContactForm.astro
> import type { FormContext } from "@aronia-cms/forms";
>
> interface Props {
>   context: FormContext;
> }
>
> const { context } = Astro.props;
> ---
> {context.sent ? (
>   <p class="aronia-form-sent" role="status" tabindex="-1" autofocus>{context.sentMessage}</p>
> ) : (
>   <form
>     method="post"
>     action={context.formAttributes.action}
>     class={context.formAttributes.className}
>     novalidate
>     data-aronia-form=""
>     data-aronia-endpoint={context.formAttributes["data-aronia-endpoint"]}
>     data-aronia-try-again={context.formAttributes["data-aronia-try-again"]}
>     data-aronia-cannot-send={context.formAttributes["data-aronia-cannot-send"]}
>     data-aronia-summary={context.formAttributes["data-aronia-summary"]}
>     data-aronia-summary-id={context.formAttributes["data-aronia-summary-id"]}
>   >
>     {context.hiddenFields.map((hidden) => <input type="hidden" name={hidden.name} value={hidden.value} />)}
>     <div class="aronia-form-protection" hidden aria-hidden="true">
>       <input type="text" name="hidden" tabindex="-1" autocomplete="off" aria-hidden="true" />
>     </div>
>     {context.notice ? (
>       <p class="aronia-form-notice" role="alert" tabindex="-1" autofocus>{context.tryAgainText}</p>
>     ) : null}
>     {context.problems.length > 0 ? (
>       <div id={context.summaryId} class="aronia-form-errors" role="alert" tabindex="-1" autofocus>
>         <p>{context.errorSummaryText}</p>
>         <ul>
>           {context.problems.map((problem) => (
>             <li><a href={`#${problem.inputId}`}>{problem.message}</a></li>
>           ))}
>         </ul>
>       </div>
>     ) : null}
>     <div {...context.fieldAttributes("email")}>
>       <label for={context.idOf("email")}>{context.labelOf("email")}</label>
>       <input
>         id={context.idOf("email")}
>         name={context.nameOf("email")}
>         type="email"
>         value={context.answerOf("email")[0] ?? ""}
>         aria-invalid={context.problemOf("email") === null ? undefined : "true"}
>         aria-describedby={context.problemOf("email") === null ? undefined : context.errorIdOf("email")}
>       />
>       {context.problemOf("email") !== null ? (
>         <p id={context.errorIdOf("email")} class="aronia-form-error">{context.problemOf("email")}</p>
>       ) : null}
>     </div>
>     <button type="submit">{context.submitText}</button>
>   </form>
> )}
> ```
>
> ```astro
> <Form value={form} locale={page.entry.locale} page={Astro.url.pathname} preview={preview !== null} form={ContactForm} />
> ```
>
> Keep the `data-aronia-*` attributes, hidden fields, and honeypot so the shared script works.

## Style the form

Forms ship unstyled on every front end, with CSS classes on each element:

| Class | Element |
| --- | --- |
| `aronia-form` | Outer wrapper around the rendered form |
| `aronia-form-form` | The `<form>` element |
| `aronia-form-field` | Wrapper for one input, its label, help text, and error |
| `aronia-form-required` | Indicator beside a required input's label |
| `aronia-form-help` | Input help text |
| `aronia-form-error` | Input validation error |
| `aronia-form-errors` | Error summary list above the inputs |
| `aronia-form-notice` | Notice shown when a submission fails or must be retried |
| `aronia-form-sent` | Confirmation message shown after submission |
| `aronia-form-preview` | Banner shown in preview mode noting nothing is submitted |
| `aronia-form-choices` | Fieldset around a single-choice or multi-choice group |
| `aronia-form-choice` | Single choice option or checkbox with its label |
| `aronia-form-text` | Static rich text block |
| `aronia-form-protection` | Hidden honeypot wrapper |

## Put several forms or copies on a page

Different forms have distinct IDs, so each unique form on a page can use instance `0`. Multiple copies of the same form on one page need distinct instance values.

> **Razor**
>
> `FormView` numbers copies automatically in render order. No instance parameter is needed.

> **TanStack Start**
>
> Pass a distinct `instance` prop to each `<Form>` and load each copy's state with the matching instance:
>
> ```tsx
> const [state0, state1] = await Promise.all([
>   readFormState({ data: { formId: form.id, instance: "0" } }),
>   readFormState({ data: { formId: form.id, instance: "1" } }),
> ]);
>
> <Form value={form} locale={locale} page={path} instance={0} state={state0} />
> <Form value={form} locale={locale} page={path} instance={1} state={state1} />
> ```
>
> State belonging to another instance is ignored.

> **Astro**
>
> Pass an explicit `instance` prop to each copy, since the default is `0`:
>
> ```astro
> <Form value={form} locale={locale} page={path} instance={0} />
> <Form value={form} locale={locale} page={path} instance={1} />
> ```
>
> `<Form>` reads state for its own instance and ignores state passed for another instance.

In development, rendering two copies with the same form ID and instance logs a console warning once. In production, duplicate instances collide on element IDs and submitted answers.

Because element IDs combine the form ID, instance, and input index, every input on the page gets a unique ID. On a `422` response, only the submitted copy shows errors and preserved answers.

## Add messages in another language

English and Norwegian messages are built in. If a site's language has no form messages configured, visitors see English and the host logs a startup warning.

> **Razor**
>
> Register custom messages in `Program.cs`:
>
> ```csharp
> using Aronia.Forms;
>
> builder.AddAronia(cms => cms
>     // …
>     .AddForms(forms => forms.AddMessages("sv", new FormMessages
>     {
>         Required = "Fältet måste fyllas i.",
>         Email = "Ange en giltig e-postadress.",
>         Sent = "Tack. Dina svar har skickats.",
>         // … any omitted message falls back to English
>     }))
>     .AddRazorForms());
> ```

> **TanStack Start and Astro**
>
> Pass `messages` to `<Form>` and to the handler or middleware `forms` option:
>
> ```tsx
> const messages = {
>   sv: {
>     required: "Fältet måste fyllas i.",
>     email: "Ange en giltig e-postadress.",
>     sent: "Tack. Dina svar har skickats.",
>   },
> };
>
> <Form value={form} locale={locale} page={path} state={state} messages={messages} />
> ```
>
> Pass the same object to `aroniaHandler({ forms: { visitorAddress, messages } })` on TanStack Start, or `aroniaMiddleware(cms, { forms: { messages } })` on Astro.

Omitted keys keep the built-in text for that language, or fall back to English. `TooShort`, `TooLong`, and other single-limit messages accept `{0}` for the limit. `NumberRange` and `DateRange` accept `{0}` and `{1}`.

## Check that it works

1. Open the page and confirm that your custom input markup appears, with the label and help text. Submit an invalid email and confirm that the error appears below the input.
2. Submit a valid answer and confirm that the confirmation message appears.
3. Put two copies of the form on one page and submit the second copy with an error. Only the second copy shows the error and keeps its answers.
4. Set the site to a language with no built-in messages and confirm that your custom text appears and that the host logs no missing-messages warning.

Source: https://getaronia.com/docs/how-to/customize-forms
