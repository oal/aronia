using Aronia.Operations.Users;
using Aronia.Problems;

namespace Aronia.Forms;

/// <summary>The rules for a form's recipients: plain email addresses, each given once, at most 50.</summary>
public static class FormsRecipients
{
    /// <summary>The most recipients a form may have.</summary>
    public const int Max = 50;

    /// <summary>The longest email address a recipient may be.</summary>
    public const int MaxEmailLength = 254;

    internal static IEnumerable<ProblemError> Check(IReadOnlyList<string>? recipients)
    {
        if (recipients is null)
        {
            yield return new ProblemError("/recipients", "badInput", "The recipients are a list of email addresses.");
            yield break;
        }
        if (recipients.Count > Max)
        {
            yield return new ProblemError("/recipients", "badInput", $"At most {Max} recipients are allowed.");
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < recipients.Count; i++)
        {
            var value = recipients[i]?.Trim() ?? "";
            if (value.Length == 0 || value.Length > MaxEmailLength || UserEmails.Normalize(value) is null)
            {
                // Never repeat the address in the problem: a recipient's address may not go into a problem.
                yield return new ProblemError($"/recipients/{i}", "badInput", $"A plain email address of at most {MaxEmailLength} characters is needed.");
            }
            else if (!seen.Add(value))
            {
                yield return new ProblemError($"/recipients/{i}", "badInput", "Each address may be given once.");
            }
        }
    }

    /// <summary>The recipients trimmed, without repeats (case is kept from the first appearance of an address).</summary>
    public static IReadOnlyList<string> Normalize(IReadOnlyList<string> recipients)
    {
        ArgumentNullException.ThrowIfNull(recipients);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(recipients.Count);
        foreach (var raw in recipients)
        {
            var address = raw?.Trim();
            if (address is { Length: > 0 } && seen.Add(address))
            {
                result.Add(address);
            }
        }
        return result;
    }
}
