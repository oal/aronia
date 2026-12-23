using System.Diagnostics.CodeAnalysis;

namespace Aronia.Content;

/// <summary>Reads an absolute URL that a request or a visitor sent.</summary>
public static class RequestUrl
{
    /// <summary>
    /// <see cref="Uri.TryCreate(string?, UriKind, out Uri?)"/> for an absolute URL, but false where that throws (two backslashes and a character
    /// that sets the text's direction), and for a host name that <see cref="Uri.IdnHost"/> would throw on later.
    /// </summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out Uri? url)
    {
        try
        {
            if (Uri.TryCreate(text, UriKind.Absolute, out url))
            {
                _ = url.IdnHost;
                return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or UriFormatException)
        {
            url = null;
            return false;
        }
    }
}
