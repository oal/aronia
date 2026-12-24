using Aronia.Content;

namespace Aronia.Core.Tests;

public sealed class RequestedPathTests
{
    [Theory]
    [InlineData("/old/a?b=1", "a")]
    [InlineData("/old/a#b", "a")]
    [InlineData("/old/a%41%2fb/", "a%41%2fb")]
    [InlineData("/old/å b\\c", "%C3%A5%20b%5Cc")]
    [InlineData("old/[a]", "[a]")]
    public void What_a_given_path_has_below_a_prefix_is_as_it_was_given(string path, string rest) => Assert.Equal(rest, RequestedPath.AsGiven(path).Below("/old"));

    [Theory]
    [InlineData("/OLD/A%3Fb", "a%3Fb")]
    [InlineData("/OLD/%C3%85%41", "%C3%A5a")]
    [InlineData("/OLD/A%2FB%2fC%FF", "a%2Fb%2fc%FF")]
    // A percent sign of the text itself stays one, whatever comes after it.
    [InlineData("/OLD/%252Fx", "%252Fx")]
    [InlineData("/OLD/%252FX%2525Y%25FFZ", "%252Fx%2525y%25FFz")]
    [InlineData("/OLD/A%25", "a%25")]
    [InlineData("/OLD/100%/%%32F", "100%25/%252F")]
    [InlineData("/OLD/%25%C3%85", "%25%C3%A5")]
    [InlineData("/OLD/", "")]
    public void What_is_below_a_prefix_is_lower_cased_and_encoded_as_often_as_it_was(string path, string rest)
    {
        var requested = RequestedPath.AsGiven(path);
        Assert.Equal(rest, requested.BelowLower("/old"));
        // The rest is what the path is looked up as in the other letter case.
        Assert.Equal(RoutePaths.LowerInvariant(requested.Path).TrimEnd('/'), RequestedPath.AsGiven("/old/" + rest).Path.TrimEnd('/'));
    }

    [Theory]
    [InlineData("/bl%C3%A5b%c3%a6r/", "/blåbær")]
    [InlineData("/blåbær", "/blåbær")]
    [InlineData("old%20page?q=%20", "/old page")]
    [InlineData("/a%3Fb%23c%5Cd", "/a?b#c\\d")]
    // Decoded once, a percent sign too.
    [InlineData("/a%2541", "/a%41")]
    [InlineData("/100%25", "/100%")]
    [InlineData("/100%", "/100%")]
    // A slash stays encoded, and what isn't UTF-8, so one encoded twice is the same path.
    [InlineData("/%C3%A5%2Fb%2fc%FF", "/å%2Fb%2fc%FF")]
    [InlineData("/%C3%A5%252Fb%25FF", "/å%2Fb%FF")]
    // As it is written, and not in the other Unicode form.
    [InlineData("/e%CC%81", "/e\u0301")]
    // Never a route's path.
    [InlineData("/a/%2E%2e/b", null)]
    [InlineData("/a/../b", null)]
    [InlineData("/a/%2E", null)]
    [InlineData("/%20/a%00", null)]
    [InlineData("//example.org/%20", null)]
    public void A_given_path_is_matched_as_a_server_would_decode_it(string path, string? matched) => Assert.Equal(matched, RequestedPath.AsGiven(path).Normalized);

    [Theory]
    [InlineData("/old/a%3Fb", "/old/a?b", "/old", "a%3Fb")]
    [InlineData("/old/a%2Fb", "/old/a%2Fb", "/old", "a%2Fb")]
    [InlineData("/old/2026/a%252Fb", "/old/2026/a%2Fb", "/old/2026", "a%252Fb")]
    [InlineData("/x/a%2F/%2F", "/x/a%2F/%2F", "/x", "a%2F/%2F")]
    [InlineData("/a%2541", "/a%41", "/", "a%2541")]
    [InlineData("/old/%4%31", "/old/%41", "/old", "%2541")]
    [InlineData("/old/%70ercent%", "/old/percent%", "/old", "percent%")]
    public void A_url_s_path_is_matched_decoded_and_kept_as_it_was_written(string written, string path, string prefix, string rest)
    {
        var requested = RequestedPath.OfUrl(new Uri("https://example.com" + written + "?q=1#top"));
        Assert.Equal((path, rest), (requested.Path, requested.Below(prefix)));
    }

    [Theory]
    [InlineData("/old/a?b", "/old/a%3Fb", "a%3Fb")]
    [InlineData("/old/a%2Fb", "/old/a%2Fb", "a%2Fb")]
    [InlineData("/old/a%2Fb", "/old/a%252Fb", "a%252Fb")]
    [InlineData("/old/a%2fb%41", "/old/a%2fb%2541", "a%2fb%2541")]
    // Not known, or another path's: what the decoded one says.
    [InlineData("/old/a?b%41%2Fc\\å", null, "a%3Fb%2541%2Fc%5C%C3%A5")]
    [InlineData("/old/a#b", "/before/a%23b", "a%23b")]
    [InlineData("/old/a%", "/old/x/../a%25", "a%25")]
    public void A_path_the_server_decoded_is_kept_as_the_request_had_it(string path, string? written, string rest) =>
        Assert.Equal((path, rest), (RequestedPath.OfServer(path, written).Path, RequestedPath.OfServer(path, written).Below("/old")));

    [Theory]
    [InlineData("/a%3Fb?q=a%20b&r=%3F", "/a%3Fb?q=a%20b&r=%3F")]
    [InlineData("/a%41?q=%41#x", "/aA?q=A")]
    [InlineData("/a%zz%?q=100%&r=%zz", "/a%zz%?q=100%&r=%zz")]
    [InlineData("/%%41B", "/%25AB")]
    public void A_url_s_path_and_query_leave_a_stray_percent_sign(string url, string expected) =>
        Assert.Equal(expected, RequestedPath.PathAndQuery(new Uri("https://example.com" + url)));
}
