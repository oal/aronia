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
