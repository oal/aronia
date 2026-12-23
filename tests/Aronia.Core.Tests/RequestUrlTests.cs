using Aronia.Content;

namespace Aronia.Core.Tests;

/// <summary>Addresses that <see cref="Uri.TryCreate(string, UriKind, out Uri)"/> throws on, or that throw once their host is read (#438).</summary>
public sealed class RequestUrlTests
{
    [Theory]
    [InlineData("\\\\\u200E")]
    [InlineData("\\/\u200F/a")]
    [InlineData("file://\\\\\u202E")]
    [InlineData("https://\u200E\u200E\u200E\u2066/")]
    [InlineData("http://a:b@\uFFFD")]
    [InlineData("a/b")]
    [InlineData("")]
    [InlineData(null)]
    public void What_is_no_url_is_false(string? text)
    {
        Assert.False(RequestUrl.TryParse(text, out var url));
        Assert.Null(url);
        Assert.NotNull(FieldValues.FormatProblem("url", text ?? ""));
    }

    [Theory]
    [InlineData("https://bl\u00E5b\u00E6r.example.com/a?b#c")]
    [InlineData("mailto:kari@example.com")]
    [InlineData("com.example.app:/callback")]
    [InlineData("http://[::1]:5180/")]
    public void A_url_is_as_it_was(string text)
    {
        Assert.True(RequestUrl.TryParse(text, out var url));
        Assert.Equal(new Uri(text).AbsoluteUri, url.AbsoluteUri);
    }
}
