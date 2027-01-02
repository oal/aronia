# Forms

How forms from editors work: what is checked and stored, how spam is handled, who can read submissions, and how long they are kept.

> **At a glance**
>
> A form is an entry that editors build and pages refer to. Visitors send it on the site, and the CMS checks and stores the answers.
>
> - [Submissions are deleted](/docs/topics/forms#how-long-submissions-are-kept) after 30 days unless the form or the host says otherwise.
> - [Reading them](/docs/topics/forms#who-can-read-submissions) takes a permission that no built-in role has.
> - [Suspected spam](/docs/topics/forms#spam) is kept apart for up to 7 days, and causes no email or event.

Editors build forms in the admin, and visitors submit them on the site. The optional `Aronia.Forms` package stores submissions and displays them in an inbox.

To set up forms on a Razor, TanStack Start, or Astro site, see [Add a contact form](/docs/how-to/contact-form).

## When to use a form from an editor

Editor-built forms suit questions whose answers a person reads, such as contact inquiries, feedback, or event sign-ups. Editors can add or change questions without a developer or a deploy.

For forms that your application code acts on, such as an order or a login, write a [standard endpoint](/docs/how-to/razor-front-end) instead. That keeps the fields strongly typed in C#.

## A form is an entry

Each form is a `form` entry with drafts, versions, changesets, and languages like any other entry. It belongs to one site. Pages reference the form, so you can place one form on multiple pages.

A form created from a page gets all of that page's languages. A form created on its own offers a language picker only when the site has multiple languages and a `[RequiresTargetLanguage]` field can reference a form. When a page's form field has `[RequiresTargetLanguage]`, you cannot publish the page in a language the form lacks. If the form has the language but is not live, the page still publishes and renders no form.

Form inputs use a [matched list](/docs/topics/content-model#matched-lists). Every language shares the same inputs in the same order, while keeping its own labels, help text, and option text. Adding a question in one language adds it to the others for translation.

| Input | Answer |
| --- | --- |
| Short text, long text | Text with optional minimum and maximum length |
| Email, phone | Validated email address or phone number |
| Number, date | Number or date with optional minimum and maximum value |
| One choice, several choices | One or more of the editor's options |
| Checkbox | A statement the visitor agrees to |
| Rich text | None (static text between inputs) |

You can also [add custom input types](/docs/how-to/form-input) or [change how a form looks](/docs/how-to/customize-forms). The JavaScript package is described in the [Forms package](/docs/ref/js/forms) reference.

An unpublished form renders nothing on the live page. To close a form at a set time, schedule its unpublish time like [any other entry](/docs/topics/content-model#publish-until).

## What happens when a visitor sends

```mermaid
sequenceDiagram
    accTitle: How a submission is handled
    accDescr: The browser posts the form to the site. The site passes it to the CMS, which checks and stores it, writes the event, and answers. Then it sends the email.
    participant B as Browser
    participant S as Site
    participant C as CMS
    B->>S: Post the form
    S->>C: Pass it on
    C->>C: Check, store, write event
    C-->>S: Sent, or problems
    S-->>B: Message or errors
    C->>C: Send the email
```

The form posts to `/__aronia/form` on the site's own origin. When the site and CMS run on the same host, the rest happens in-process.

The server validates every answer against the currently published form. If any field fails validation, the visitor sees errors beside those inputs and keeps their entered values. Nothing is stored until every answer is valid.

Pages with forms remain cacheable because forms do not use antiforgery tokens. Instead, the site rejects posts from other origins.

In a [preview](/docs/topics/preview), the server validates the answers without storing or sending anything, and the form notes this to the editor.

## Spam

Every form includes a hidden honeypot field. If a submission fills it in, Aronia marks the submission as suspected spam. You can add custom checks, such as a captcha service, by registering an `IFormSpamCheck`:

```csharp
builder.Services.AddScoped<IFormSpamCheck, MySpamCheck>();
```

Suspected spam is stored under **Spam** in the admin, without sending emails or writing events. The visitor receives the same confirmation response as a normal submission. If someone marks an item **Not spam**, it moves to the inbox under standard retention and sends its email and event, unless they were already sent.

Outside development, each visitor IP address can submit 10 times per minute by default. The IP address is not stored.

## The inbox

**Forms** in the admin lists every form and its count of unhandled submissions. Open a form to read submissions, mark them as handled, delete them, or export them as CSV.

The inbox is for reading and triaging submissions, not replying or assigning tickets. To handle workflows elsewhere, [forward submissions](/docs/how-to/form-submissions) to another system.

Agents cannot read submissions. They can list forms, see submission counts, and help build forms.

## Who can read submissions

Reading submissions requires the [`forms.readSubmissions`](/docs/ref/permissions#explicit-permissions) permission. No built-in role includes it, not even `admin`, because submissions often contain personal data. Add it explicitly to a role in your host configuration.

Users without `forms.readSubmissions` still see the list of forms and how many submissions each has.

You can scope a grant to a specific site or language. A user restricted to one language cannot export submissions, view recipients, or see total submission counts.

## How long submissions are kept

Submissions are deleted after 30 days by default. Change the host default with `Aronia:Forms:DefaultRetentionDays`, or let editors set a per-form retention period up to `Aronia:Forms:MaxRetentionDays` (365 days by default). These settings are listed in [Configuration](/docs/ref/configuration).

Suspected spam is deleted 7 days after it is marked as spam, or earlier if the form's normal retention expires first. Marking it as spam again does not extend that deadline.

Retention is calculated when a submission arrives. Changing a form's retention period later affects only new submissions.

If someone deletes a form, its submissions remain in the inbox until their retention expires, and any queued emails still send.

## Email

A form can notify up to 50 recipients. Each recipient gets an individual email in the submission's language. When the form includes an email input and the visitor fills it in, replies go to the visitor.

Recipient addresses are not part of the form's content. Configure them under **Recipients** in the inbox; changes take effect immediately without publishing.

Failed emails retry 8 times over about an hour before the inbox marks them as failed. If the host has no email sender configured, the inbox shows the failure immediately. Email failures do not affect storing the submission.

If a mail server accepts a message and then drops the connection, a recipient may receive a duplicate email.

## Where answers are stored

Submission answers live only in the forms package's own tables and in notification emails. They are excluded from the event log, webhook deliveries, job runs, the search index, and host logs. [Environment sync](/docs/topics/sync) does not copy them.

Database backups include the forms tables, so [restored copies](/docs/how-to/backups) contain them as well.

Source: https://getaronia.com/docs/topics/forms
