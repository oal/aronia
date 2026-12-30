namespace Aronia.Forms.Razor;

/// <summary>
/// The query parameter on the page a sent form goes back to: a new random value per post, so no cache in front of the
/// site has that address. It shows no message by itself: the message still comes from the cookie alone.
/// </summary>
internal static class FormSentQuery
{
    public const string Name = "aronia_form";

    public static string Value() => Guid.CreateVersion7().ToString("N");

    public static bool IsPresent(HttpRequest request) =>
        request.Query.ContainsKey(Name);
}

/// <summary>
/// The cookie that tells a page a form was sent, so the message shows in the form's place without putting it in
/// the address. It lasts a minute, is HttpOnly and names only the form and its place on the page.
/// </summary>
internal static class FormSentCookie
{
    public const string Name = "aronia_form_sent";

    public const int MaxAgeSeconds = 60;

    public static string Value(Guid formId, string instance) => $"{formId:D}:{instance}";

    public static bool Matches(HttpRequest request, Guid formId, string instance)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Cookies.TryGetValue(Name, out var value)
            && string.Equals(value, Value(formId, instance), StringComparison.Ordinal);
    }

    public static string Header(Guid formId, string instance, bool secure) =>
        $"{Name}={Value(formId, instance)}; Max-Age={MaxAgeSeconds}; Path=/; HttpOnly; SameSite=Lax" + (secure ? "; Secure" : "");
}
