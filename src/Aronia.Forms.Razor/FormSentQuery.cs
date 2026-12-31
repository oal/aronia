namespace Aronia.Forms.Razor;

/// <summary>
/// The query parameter on the page a sent form goes back to: a new random value per post, so no cache in front of the
/// site has that address. It shows no message by itself: the message still comes from the cookie alone, and only when
/// both are present.
/// </summary>
internal static class FormSentQuery
{
    public const string Name = "aronia_form";

    public static string Value() => Guid.CreateVersion7().ToString("N");

    public static bool IsPresent(HttpRequest request) => request.Query.ContainsKey(Name);
}
