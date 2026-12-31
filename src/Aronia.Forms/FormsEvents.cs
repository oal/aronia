using Aronia.Events;

namespace Aronia.Forms;

/// <summary>The forms package's event types.</summary>
public static class FormsEvents
{
    /// <summary>
    /// A form's recipients changed. The actor is who changed them and the payload holds only the form's id, its site
    /// and the number of recipients, never an address.
    /// </summary>
    public static readonly EventType RecipientsChanged = new("form.recipientsChanged", EventRetention.Audit);

    /// <summary>
    /// A visitor sent a submission that is passed on. The payload holds only the ids of the submission and the form,
    /// the site and the language, never an answer, an address or a title. Read the answers with
    /// <c>forms.getSubmission</c>.
    /// </summary>
    public static readonly EventType Submitted = new("form.submitted", EventRetention.Audit);

    /// <summary>The event types the forms package registers with <c>cms.AddEventTypes</c>.</summary>
    public static readonly ModuleEventType[] Registered =
    [
        new(RecipientsChanged, new LocalizedText("Form recipients changed", "Mottakere av skjema endret")),
        new(Submitted, new LocalizedText("Form submitted", "Skjema sendt")),
    ];
}

/// <summary><c>form.recipientsChanged</c>: the form, its site and how many recipients it has now. Never an address.</summary>
public sealed record FormRecipientsChangedPayload(Guid Form, string Site, int Count);

/// <summary><c>form.submitted</c>: the submission and its form, the site and the submission's language. Never an answer.</summary>
public sealed record FormSubmittedPayload(Guid Submission, Guid Form, string Site, string Locale);
