# Pass form submissions on

Forward form submissions to another system using a host job or a webhook.

> **At a glance**
>
> The `form.submitted` event carries submission and form IDs without answers. Your code fetches answers via `forms.getSubmission`.
>
> - [A host job](/docs/how-to/form-submissions#with-a-job-in-the-host) needs a role grant for `system:{job name}`.
> - [A webhook receiver](/docs/how-to/form-submissions#with-a-webhook) needs a service token with the `forms:read` scope.
> - Suspected spam does not emit an event.

Forward form submissions to another system, such as a CRM or team chat, using either a host job or a webhook.

You need a site [with forms configured](/docs/how-to/contact-form). If you only need email notifications, [add recipients to the form](/docs/how-to/contact-form#7-send-submissions-by-email) instead. For how forms work, see [Forms](/docs/topics/forms).

## How a submission is passed on

When a visitor submits a form, the host writes a `form.submitted` event containing the submission ID, form ID, site, and language. The event never includes the answers, keeping personal data out of the event log and webhook delivery histories.

Your handler or receiver reads the answers using `forms.getSubmission`, which requires the `forms.readSubmissions` permission.

Suspected spam does not emit an event. If an editor later marks it as **Not spam**, the host writes the event then.

## With a job in the host

An [event handler](/docs/topics/event-handlers) listens for `form.submitted` and queues a [job](/docs/topics/jobs). The job fetches the answers and sends them to the external system. If that system is down, Aronia retries the job automatically.

```csharp
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Aronia.Events;
using Aronia.Forms;
using Aronia.Jobs;

public sealed class OnFormSubmitted : IEventHandler
{
    public static EventHandlerDefinition Definition => new("register.contacts", ["form.submitted"]);

    public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken ct)
    {
        var sent = e.Payload(FormsJsonContext.Default.FormSubmittedPayload);
        return context.Jobs.QueueAsync<SendContact, SendContactInput>(new(sent.Form, sent.Submission), ct: ct);
    }
}

public sealed record SendContactInput(Guid Form, Guid Submission);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(SendContactInput))]
public sealed partial class ContactJson : JsonSerializerContext;

public sealed class SendContact(IHttpClientFactory http) : IJob<SendContactInput>
{
    public static JobDefinition Definition => new("register.sendContact", null)
    {
        Description = "Sends a form submission to the customer register.",
    };

    public static JsonTypeInfo<SendContactInput> InputType => ContactJson.Default.SendContactInput;

    public async Task<JsonNode?> RunAsync(JobContext context, SendContactInput? input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var submission = await context.ExecuteAsync(
            new GetFormSubmission { Form = input.Form, Submission = input.Submission }, cancellationToken);
        string? Answer(string name) => submission.Answers.FirstOrDefault(a => a.Name == name)?.Values.FirstOrDefault();

        using var response = await http.CreateClient().PostAsJsonAsync(
            "https://register.example.com/contacts",
            new { id = submission.Id, email = Answer("email"), message = Answer("message") },
            cancellationToken);
        response.EnsureSuccessStatusCode();
        return null;
    }
}
```

The `Answer` helper looks up fields by the input's **Name** set in the admin. Always match by name rather than label, because labels can change and vary by language. For choice inputs, `Values` contains the option keys and `Options` contains the option labels.

Register both the event handler and the job in `Program.cs`:

```csharp
builder.Services.AddHttpClient();
builder.AddAronia(cms => cms
    // …
    .AddRazorForms()
    .AddEventHandler<OnFormSubmitted>()
    .AddJob<SendContact, SendContactInput>());
```

Jobs run as `system:{name}` and cannot read submissions by default. Grant the job a role with `forms.readSubmissions` in your host configuration:

```json
{
  "Aronia": {
    "Access": {
      "Roles": {
        "formsReader": ["content.read", "forms.readSubmissions"]
      },
      "Grants": {
        "contacts": { "User": "system:register.sendContact", "Roles": ["formsReader"] }
      }
    }
  }
}
```

> **Warning: Keep the answers out of the job's result**
>
> Job inputs, results, and errors are stored with the run history and visible to anyone who can run jobs. Return IDs or `null`, and never include form answers in exception messages.

A retried job may deliver the same submission more than once. Include the submission ID in your payload so the receiving system can deduplicate it.

## With a webhook

If the receiving service runs outside the host, create a [webhook](/docs/how-to/receive-webhooks) subscribed to `form.submitted`. When the webhook fires, the receiver fetches the answers from the Authoring API:

```sh
curl https://cms.example.com/api/authoring/v1/forms/{form}/submissions/{submission} \
  -H "Authorization: Bearer ars_..."
```

This call needs a service token with the `forms:read` scope and a role that includes `forms.readSubmissions` (such as `formsReader` above). You must hold `forms.readSubmissions` across all sites and languages to create the token:

```sh
dotnet aronia login --admin --env production
dotnet aronia op tokens.create kind=service name="Contacts" scopes='["forms:read"]' roles='["formsReader"]' --env production
```

This token can read and delete submissions for every form and edit email recipients. Store it like a password.

## Check that it works

1. Submit the form on the site.
2. Run `dotnet aronia jobs show register.sendContact`, or open **System** in the admin and verify that the latest run succeeded.
3. For a webhook, inspect its delivery log under **System**.

If the job fails saying `forms.getSubmission` requires `forms.readSubmissions`, check the job's role and grant. If it reports that the submission does not exist, either the submission was deleted before the job ran or the grant does not cover the form's site.

Source: https://getaronia.com/docs/how-to/form-submissions
