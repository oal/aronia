using System.Text;

namespace Aronia.Storage;

/// <summary>Text from outside (another server's answer, an exception's message that quotes one) as every storage takes it.</summary>
internal static class StoredText
{
    /// <summary>The text with each NUL and each half of a surrogate pair, which Postgres' text refuses, as U+FFFD.</summary>
    public static string Of(string text) => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text.Replace('\0', '\uFFFD')));
}
