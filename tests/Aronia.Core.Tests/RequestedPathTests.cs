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
    [InlineData("/bl%C3%A5b%c3%a6r/", "/blåbær")]
    [InlineData("old%20page?q=%20", "/old page")]
    [InlineData("/a%3Fb%23c%25d%5Ce", "/a?b#c%d\\e")]
    // Decoded once.
    [InlineData("/a%2541", "/a%41")]
    // A slash stays encoded, and what isn't UTF-8.
    [InlineData("/%C3%A5%2Fb%2fc%FF", "/å%2Fb%2fc%FF")]
    // No other path, so nothing more to look up.
    [InlineData("/blåbær", null)]
    [InlineData("/a/b?q=%20", null)]
    [InlineData("/a%2Fb", null)]
    [InlineData("/100%", null)]
    [InlineData("/a%zz%FF", null)]
    // Never a route's path.
    [InlineData("/a/%2E%2e/b", null)]
    [InlineData("/a/%2E", null)]
    [InlineData("/%20/a%00", null)]
    [InlineData("//example.org/%20", null)]
    public void A_given_path_is_also_the_one_a_server_would_decode_it_to(string path, string? decoded) => Assert.Equal(decoded, RequestedPath.AsGiven(path).Decoded);

    [Theory]
    [InlineData("/bl%C3%A5b%c3%a6r/", "/blåbær")]
    [InlineData("/blåbær", "/blåbær")]
    [InlineData("/old%20page?q=%20", "/old page")]
    [InlineData("/a%3Fb%23c", "/a?b#c")]
    // A percent sign, written as one or encoded.
    [InlineData("/100%25", "/100%")]
    [InlineData("/100%", "/100%")]
    [InlineData("/a%2541", "/a%41")]
    // An encoded slash and what isn't UTF-8 stay; one that was encoded twice isn't one, so nothing of its path is converted.
    [InlineData("/%C3%A5%2Fb%2fc%FF", "/å%2Fb%2fc%FF")]
    [InlineData("/%C3%A5%252Fb", "/%C3%A5%252Fb")]
    [InlineData("/a%%32%46b", "/a%%32%46b")]
    [InlineData("/a%25FF", "/a%25FF")]
    [InlineData("/a%25%46%46", "/a%25%46%46")]
    // As it is written, and not in the other Unicode form.
    [InlineData("/e%CC%81", "/e\u0301")]
    [InlineData("/a%00", "/a%00")]
    [InlineData("/%C3%A5/%2E%2E", "/%C3%A5/%2E%2E")]
    [InlineData("//example.org/%20", null)]
    [InlineData("/a/../b", null)]
    [InlineData("", null)]
    public void A_redirect_s_address_is_the_path_its_requests_are_matched_on(string written, string? path) => Assert.Equal(path, RequestedPath.RouteOf(written));

    [Fact]
    public void A_path_that_is_decoded_already_is_not_decoded_again()
    {
        Assert.Null(RequestedPath.OfUrl(new Uri("https://example.com/a%2541")).Decoded);
        Assert.Null(RequestedPath.OfServer("/a%41", "/a%2541").Decoded);
    }

    [Theory]
    [InlineData("/old/a%3Fb", "/old/a?b", "/old", "a%3Fb")]
    [InlineData("/old%2Fa%2Fb", "/old/a/b", "/old", "a%2Fb")]
    [InlineData("/old%2F2026/a%252Fb", "/old/2026/a%2Fb", "/old/2026", "a%252Fb")]
    [InlineData("/x%2Fa%2F/%2F", "/x/a///", "/x", "a%2F/%2F")]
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
