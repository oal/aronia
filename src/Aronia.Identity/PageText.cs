using System.Text;
using Microsoft.AspNetCore.Http;
using Aronia.Localization;
using Aronia.Operations.Users;
using Aronia.Storage;

namespace Aronia.Identity;

/// <summary>
/// The host's text in the language of one page (docs/spec/13-admin.md#choosing-the-language): the person's preference
/// when the page knows who they are, else the browser's <c>Accept-Language</c> among <see cref="UiLanguages.All"/>, else
/// English. <see cref="this[string]"/> is plain text (encode it into HTML); <see cref="Html"/> fills a text's
/// placeholders with HTML the caller already encoded.
/// </summary>
internal sealed class PageText(string language)
{
    public string Language { get; } = language;

    public string this[string key] => HostText.Get(key, Language);

    /// <summary>A text with its placeholders filled in, as plain text.</summary>
    public string Format(string key, params object?[] args) => HostText.Format(key, Language, args);

    /// <summary>A text as HTML: the text encoded, its placeholders filled with HTML fragments (encoded by the caller).</summary>
    public string Html(string key, params string[] html) => string.Format(HostText.Culture(Language), Encode(this[key]), html);

    /// <summary>A moment as this language writes it.</summary>
    public string When(DateTimeOffset at) => HostText.DateTime(at, Language);

    /// <summary>A problem from the domain core or the authorization server, in this language.</summary>
    public string Of(UserAccountException problem) => problem.MessageIn(Language);

    public string Of(OAuthClientException problem) => problem.MessageIn(Language);

    /// <summary>The passkey script's messages, as the <c>#passkey</c> form's data attributes (the script itself is fixed, for its CSP hash).</summary>
    public string PasskeyMessages() =>
        $" data-unsupported=\"{Encode(this["Passkey.Unsupported"])}\" data-waiting=\"{Encode(this["Passkey.Waiting"])}\"" +
        $" data-server-refused=\"{Encode(this["Passkey.ServerRefused"])}\" data-refused=\"{Encode(this["Passkey.Refused"])}\" data-cancelled=\"{Encode(this["Passkey.Cancelled"])}\"";

    /// <summary>The language for a page: the person's preference when the page knows who they are, else the browser's.</summary>
    public static PageText Of(HttpContext context, UserRow? person = null) =>
        new(UiLanguages.Negotiate(person?.Language, context.Request.Headers.AcceptLanguage.ToString()));

    /// <summary>HTML-encodes text for an element or a quoted attribute (the page is UTF-8, so letters such as ø stay as they are).</summary>
    public static string Encode(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }
        var html = new StringBuilder(value.Length + 16);
        foreach (var c in value)
        {
            _ = c switch
            {
                '&' => html.Append("&amp;"),
                '<' => html.Append("&lt;"),
                '>' => html.Append("&gt;"),
                '"' => html.Append("&quot;"),
                '\'' => html.Append("&#39;"),
                _ => html.Append(c),
            };
        }
        return html.ToString();
    }
}
