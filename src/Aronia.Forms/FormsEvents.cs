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

    /// <summary>The event types the forms package registers with <c>cms.AddEventTypes</c>.</summary>
    public static readonly ModuleEventType[] Registered =
    [
        new(RecipientsChanged, new LocalizedText("Form recipients changed", "Mottakere av skjema endret")),
    ];
}

/// <summary><c>form.recipientsChanged</c>: the form, its site and how many recipients it has now. Never an address.</summary>
public sealed record FormRecipientsChangedPayload(Guid Form, string Site, int Count);
