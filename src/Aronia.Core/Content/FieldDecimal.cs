using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

#if ARONIA_CLI
namespace Aronia.Cli.Content;
#else
namespace Aronia.Content;
#endif

/// <summary>The rule for a decimal field's value: what its text may look like and whether a decimal holds it exactly.</summary>
internal static partial class FieldDecimal
{
    public enum Read
    {
        Ok,
        Invalid,
        TooPrecise,
    }

    /// <summary>
    /// Reads a decimal field's value: a JSON number, or a string in invariant culture without an exponent or leading
    /// zeros. <see cref="Read.TooPrecise"/> when the number parses but doesn't fit a decimal's 28-29 significant digits.
    /// </summary>
    public static Read TryParse(JsonNode value, out decimal number)
    {
        number = 0;
        var kind = value.GetValueKind();
        if (kind is not (JsonValueKind.String or JsonValueKind.Number))
        {
            return Read.Invalid;
        }
        var written = kind == JsonValueKind.String;
        var text = written ? value.GetValue<string>() : value.ToJsonString();
        if (written && !Pattern().IsMatch(text))
        {
            return Read.Invalid;
        }
        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return Read.Invalid;
        }
        // decimal.Parse rounds silently past 28-29 significant digits; a value that doesn't fit exactly is refused.
        if (Canonical(text) != Canonical(parsed.ToString(CultureInfo.InvariantCulture)))
        {
            return Read.TooPrecise;
        }
        number = parsed;
        return Read.Ok;
    }

    /// <summary>A decimal as the wire carries it: no exponent, no trailing zeros.</summary>
    public static string Format(decimal number) => number.ToString("0.############################", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    /// <summary>
    /// A decimal number's exact value as (sign, significant digits, exponent), with no leading or trailing zeros, so two
    /// spellings of one value compare equal ("1.50" and "15e-1"). Zero is "0".
    /// </summary>
    private static string Canonical(string text)
    {
        var s = text.Trim();
        var negative = s.StartsWith('-');
        s = s.TrimStart('-', '+');
        var exponent = 0;
        var e = s.IndexOfAny(['e', 'E']);
        if (e >= 0)
        {
            // JSON sets no limit on an exponent. One past an int is far from any a decimal has, so its sign doesn't matter.
            exponent = int.TryParse(s[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var written) ? written : int.MaxValue / 2;
            s = s[..e];
        }
        var dot = s.IndexOf('.');
        if (dot >= 0)
        {
            exponent -= s.Length - dot - 1;
            s = s.Remove(dot, 1);
        }
        var digits = s.TrimStart('0');
        var trimmed = digits.TrimEnd('0');
        exponent += digits.Length - trimmed.Length;
        return trimmed.Length == 0 ? "0" : $"{(negative ? "-" : "")}{trimmed}e{exponent}";
    }
}
