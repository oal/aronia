using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using Aronia.Json;
using Aronia.Problems;
using Aronia.Reading;

namespace Aronia.Forms;

/// <summary>
/// One form's posted body, read with the same limits everywhere: 256 KiB, the endpoint's text lengths and answer keys,
/// and answers as text or lists of texts. A JSON body or an <c>application/x-www-form-urlencoded</c> one (from a plain
/// form) becomes the same values.
/// </summary>
internal sealed record FormSubmissionBody
{
    public Guid? Id { get; init; }

    public required Guid Form { get; init; }

    public string? Site { get; init; }

    public required string Locale { get; init; }

    public required string Page { get; init; }

    public required IReadOnlyDictionary<string, FormAnswer> Answers { get; init; }

    public string? Hidden { get; init; }

    public string? PreviewToken { get; init; }

    /// <summary>The form's place on the page, for a page with two forms or the same one twice. Empty or absent means the first form, <c>0</c>.</summary>
    public string? Instance { get; init; }
}

/// <summary>
/// Reads a submitted form's body, for the CMS's endpoint and a Razor site taking posts in process. The body is at most
/// <see cref="FormSubmissions.MaxBodyBytes"/> bytes; problems name no posted value.
/// </summary>
internal static class FormSubmissionBodies
{
    public const int MaxSiteLength = 100;

    public const int MaxLocaleLength = 100;

    public const int MaxHiddenLength = 10_000;

    public const int MaxPreviewTokenLength = 1000;

    public const int MaxInstanceLength = 100;

    public const int MaxKeyLength = 200;

    private const string AnswerPrefix = "answers[";

    /// <summary>
    /// Reads the body. <paramref name="forms"/> accepts an <c>application/x-www-form-urlencoded</c> body from a plain
    /// form beside JSON; a CMS endpoint takes JSON only. <paramref name="requireSite"/> and <paramref name="requireId"/>
    /// are for the CMS's endpoint; a site supplies the site itself and makes an id for a plain form post.
    /// </summary>
    public static async ValueTask<FormSubmissionBody> ReadAsync(HttpRequest request, bool forms, bool requireSite, bool requireId, CancellationToken ct)
    {
        var json = false;
        if (MediaTypeHeaderValue.TryParse(request.ContentType, out var type))
        {
            json = type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase);
            if (!json && !(forms && type.MediaType.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)))
            {
                throw Bad(StatusCodes.Status415UnsupportedMediaType, forms
                    ? "The body is application/json or application/x-www-form-urlencoded."
                    : "The body is application/json.");
            }
        }
        else
        {
            throw Bad(StatusCodes.Status415UnsupportedMediaType, forms
                ? "The body is application/json or application/x-www-form-urlencoded."
                : "The body is application/json.");
        }
        var bytes = await ReadBytesAsync(request, ct).ConfigureAwait(false);
        if (json)
        {
            try
            {
                return ParseJson(RequestJson.Parse(bytes) as JsonObject
                    ?? throw Bad(StatusCodes.Status400BadRequest, "The body is a JSON object with the submission."), requireSite, requireId);
            }
            catch (JsonException)
            {
                throw Bad(StatusCodes.Status400BadRequest, "The body isn't valid JSON.");
            }
            catch (ArgumentException)
            {
                throw Bad(StatusCodes.Status400BadRequest, "The body isn't valid JSON.");
            }
            catch (InvalidOperationException)
            {
                throw Bad(StatusCodes.Status400BadRequest, "The body isn't valid JSON.");
            }
        }
        return ParseForm(Encoding.UTF8.GetString(bytes), requireSite, requireId);
    }

    private static async ValueTask<byte[]> ReadBytesAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > FormSubmissions.MaxBodyBytes)
        {
            throw TooLarge();
        }
        const int chunkSize = 8192;
        var initial = request.ContentLength is { } contentLength && contentLength > 0
            ? (int)Math.Min(contentLength, FormSubmissions.MaxBodyBytes) : chunkSize;
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(initial, chunkSize));
        try
        {
            var length = 0;
            while (true)
            {
                if (length == buffer.Length)
                {
                    if (buffer.Length > FormSubmissions.MaxBodyBytes)
                    {
                        throw TooLarge();
                    }
                    var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, length).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
                var read = await request.Body.ReadAsync(buffer.AsMemory(length, buffer.Length - length), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
                length += read;
                if (length > FormSubmissions.MaxBodyBytes)
                {
                    throw TooLarge();
                }
            }
            return buffer.AsSpan(0, length).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static FormSubmissionBody ParseJson(JsonObject body, bool requireSite, bool requireId)
    {
        var id = OptionalUuid(body, "id");
        if (requireId && id is null)
        {
            throw Bad(StatusCodes.Status400BadRequest, "'id' is a non-empty UUID.");
        }
        var form = Uuid(body, "form");
        var site = requireSite ? RequiredText(body, "site", MaxSiteLength) : OptionalText(body, "site", MaxSiteLength);
        var locale = RequiredText(body, "locale", MaxLocaleLength);
        var page = Page(body);
        var hidden = OptionalText(body, "hidden", MaxHiddenLength);
        var previewToken = OptionalText(body, "previewToken", MaxPreviewTokenLength);
        var instance = OptionalText(body, "instance", MaxInstanceLength);
        var answers = Answers(body);
        return new FormSubmissionBody
        {
            Id = id,
            Form = form,
            Site = site,
            Locale = locale,
            Page = page,
            Answers = answers,
            Hidden = hidden,
            PreviewToken = previewToken,
            Instance = InstanceOf(instance),
        };
    }

    private static string InstanceOf(string? instance)
    {
        if (string.IsNullOrEmpty(instance))
        {
            return "0";
        }
        // One to three ASCII digits only: text from a post never reaches the sent cookie.
        if (instance.Length > 3 || !instance.All(char.IsAsciiDigit))
        {
            throw Bad(StatusCodes.Status400BadRequest, "'instance' is one to three digits.");
        }
        return int.Parse(instance, System.Globalization.CultureInfo.InvariantCulture)
            .ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static FormSubmissionBody ParseForm(string text, bool requireSite, bool requireId)
    {
        string? formField = null, localeField = null, pageField = null, idField = null, siteField = null;
        string? hiddenField = null, previewTokenField = null, instanceField = null;
        var answers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        try
        {
            var fields = QueryHelpers.ParseQuery(text);
            foreach (var (name, values) in fields)
            {
                var first = values.Count == 0 ? "" : values.ToString();
                switch (name)
                {
                    case "id":
                        idField = first;
                        break;
                    case "form":
                        formField = first;
                        break;
                    case "site":
                        siteField = first;
                        break;
                    case "locale":
                        localeField = first;
                        break;
                    case "page":
                        pageField = first;
                        break;
                    case "hidden":
                        hiddenField = first;
                        break;
                    case "previewToken":
                        previewTokenField = values.Count == 0 ? "" : values[0] ?? "";
                        break;
                    case "instance":
                        instanceField = first;
                        break;
                    default:
                        if (name.Length > AnswerPrefix.Length + 1 && name.StartsWith(AnswerPrefix, StringComparison.Ordinal) && name.EndsWith(']'))
                        {
                            var key = name[AnswerPrefix.Length..^1];
                            if (key.Length is 0 or > MaxKeyLength || !FormText.IsUsable(key))
                            {
                                throw Bad(StatusCodes.Status400BadRequest, "Each answer's input key is 1 to 200 characters without unusable characters.");
                            }
                            if (!answers.TryGetValue(key, out var list))
                            {
                                answers[key] = list = [];
                            }
                            foreach (var value in values)
                            {
                                list.Add(value ?? "");
                            }
                        }
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is UriFormatException or FormatException or InvalidOperationException)
        {
            throw Bad(StatusCodes.Status400BadRequest, "The body isn't a valid form.");
        }
        var parsedId = idField is null ? null : OptionalUuid(idField, "id");
        if (requireId && parsedId is null)
        {
            throw Bad(StatusCodes.Status400BadRequest, "'id' is a non-empty UUID.");
        }
        if (!Guid.TryParse(formField, out var formId) || formId == Guid.Empty)
        {
            throw Bad(StatusCodes.Status400BadRequest, "'form' is a non-empty UUID.");
        }
        var siteText = requireSite ? RequiredText(siteField ?? "", "site", MaxSiteLength) : siteField is null ? null : OptionalText(siteField, "site", MaxSiteLength);
        var localeText = RequiredText(localeField ?? "", "locale", MaxLocaleLength);
        var pageText = PageText(pageField ?? "");
        var hiddenText = hiddenField is null ? null : OptionalText(hiddenField, "hidden", MaxHiddenLength);
        var previewText = previewTokenField is null ? null : OptionalText(previewTokenField, "previewToken", MaxPreviewTokenLength);
        var instanceText = instanceField is null ? null : OptionalText(instanceField, "instance", MaxInstanceLength);
        return new FormSubmissionBody
        {
            Id = parsedId,
            Form = formId,
            Site = siteText,
            Locale = localeText,
            Page = pageText,
            Answers = answers.ToDictionary(pair => pair.Key, pair => new FormAnswer(pair.Value), StringComparer.Ordinal),
            Hidden = hiddenText,
            PreviewToken = previewText,
            Instance = InstanceOf(instanceText),
        };
    }

    private static Guid? OptionalUuid(JsonObject body, string name)
    {
        if (!body.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }
        return Uuid(body, name);
    }

    private static Guid? OptionalUuid(string text, string name)
    {
        if (text.Length == 0)
        {
            return null;
        }
        if (Guid.TryParse(text, out var id) && id != Guid.Empty)
        {
            return id;
        }
        throw Bad(StatusCodes.Status400BadRequest, $"'{name}' is a non-empty UUID.");
    }

    private static Guid Uuid(JsonObject body, string name)
    {
        if (body[name] is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id) && id != Guid.Empty)
        {
            return id;
        }
        throw Bad(StatusCodes.Status400BadRequest, $"'{name}' is a non-empty UUID.");
    }

    private static string Page(JsonObject body)
    {
        if (body["page"] is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text))
        {
            throw Bad(StatusCodes.Status400BadRequest, "'page' is a text.");
        }
        return PageText(text);
    }

    private static string PageText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw Bad(StatusCodes.Status400BadRequest, "'page' is a text.");
        }
        CheckUsable("page", text);
        return FormText.Page(text);
    }

    private static string RequiredText(JsonObject body, string name, int maxLength)
    {
        if (body[name] is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text))
        {
            throw Bad(StatusCodes.Status400BadRequest, $"'{name}' is a text.");
        }
        return RequiredText(text, name, maxLength);
    }

    private static string RequiredText(string text, string name, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw Bad(StatusCodes.Status400BadRequest, $"'{name}' is a text.");
        }
        if (text.Length > maxLength)
        {
            throw Bad(StatusCodes.Status400BadRequest, $"'{name}' is longer than {maxLength} characters.");
        }
        CheckUsable(name, text);
        return text.Trim();
    }

    private static void CheckUsable(string name, string text)
    {
        if (!FormText.IsUsable(text))
        {
            throw Bad(StatusCodes.Status400BadRequest, $"'{name}' has characters that can't be used.");
        }
    }

    private static string? OptionalText(JsonObject body, string name, int maxLength)
    {
        var node = body[name];
        if (node is null)
        {
            return null;
        }
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text))
        {
            throw Bad(StatusCodes.Status400BadRequest, $"'{name}' is a text.");
        }
        return OptionalText(text, name, maxLength);
    }

    private static string? OptionalText(string text, string name, int maxLength)
    {
        if (text.Length > maxLength)
        {
            throw Bad(StatusCodes.Status400BadRequest, $"'{name}' is longer than {maxLength} characters.");
        }
        CheckUsable(name, text);
        return text;
    }

    private static Dictionary<string, FormAnswer> Answers(JsonObject body)
    {
        if (body["answers"] is not JsonObject answers)
        {
            throw Bad(StatusCodes.Status400BadRequest, "'answers' is an object of answers by input key.");
        }
        var result = new Dictionary<string, FormAnswer>(StringComparer.Ordinal);
        foreach (var (key, node) in answers)
        {
            if (key.Length is 0 or > MaxKeyLength || !FormText.IsUsable(key))
            {
                throw Bad(StatusCodes.Status400BadRequest, "Each answer's input key is 1 to 200 characters without unusable characters.");
            }
            switch (node)
            {
                case null:
                    result[key] = new FormAnswer([]);
                    break;
                case JsonValue value when value.TryGetValue<string>(out var text):
                    result[key] = FormAnswer.FromText(text);
                    break;
                case JsonArray list:
                    var values = new List<string>(list.Count);
                    foreach (var item in list)
                    {
                        if (item is not JsonValue itemValue || !itemValue.TryGetValue<string>(out var itemText))
                        {
                            throw Bad(StatusCodes.Status400BadRequest, "Each answer is a text or a list of texts.");
                        }
                        values.Add(itemText);
                    }
                    result[key] = new FormAnswer(values);
                    break;
                default:
                    throw Bad(StatusCodes.Status400BadRequest, "Each answer is a text or a list of texts.");
            }
        }
        return result;
    }

    private static ProblemException TooLarge() => new(Fail.Usage(UsageReason.TooComplex,
        $"The body is larger than {FormSubmissions.MaxBodyBytes} bytes.", "Send fewer or shorter answers.").Problem with { Status = StatusCodes.Status413PayloadTooLarge });

    private static ProblemException Bad(int status, string detail) =>
        new(Fail.Usage(UsageReason.BadInput, detail).Problem with { Status = status });
}

/// <summary>The headers the CMS's endpoint reads from a site's server; shared with a Razor site that sends them itself.</summary>
internal static class FormSubmissionHeaders
{
    /// <summary>
    /// The visitor's groups from <c>Aronia-Visitor-Groups</c>: absent or <c>public</c> is a visitor who isn't signed in
    /// (null), while the Query API without it uses all of its read token's groups; an empty value or <c>signedIn</c> is
    /// a signed-in visitor in no group. The header's own parsing is shared with the Query API's
    /// <see cref="ReadScopes.WithVisitorGroups"/>.
    /// </summary>
    public static IReadOnlyCollection<string>? VisitorGroups(HttpRequest http) =>
        http.Headers.TryGetValue(ReadScopes.VisitorGroupsHeader, out var header) ? ReadScopes.ParseVisitorGroups(header.ToString()) : null;

    public static string? VisitorAddress(HttpRequest http) =>
        http.Headers.TryGetValue(FormSubmissionEndpoints.VisitorAddressHeader, out var values) && values.Count == 1 && !string.IsNullOrWhiteSpace(values[0])
            ? values[0]!.Trim() : null;
}
