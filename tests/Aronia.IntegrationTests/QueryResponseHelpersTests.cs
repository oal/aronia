using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Aronia.AspNetCore;

namespace Aronia.IntegrationTests;

/// <summary>The Query API's ETag and conditional request helpers.</summary>
public sealed class QueryResponseHelpersTests
{
    [Fact]
    public void ETag_is_the_quoted_lowercase_sha256_prefix()
    {
        var body = Encoding.UTF8.GetBytes("{\"a\":\"é\"}");
        var expected = "\"" + Convert.ToHexStringLower(SHA256.HashData(body))[..32] + "\"";
        var actual = QueryEndpoints.ETagOf(body);
        Assert.Equal(expected, actual);
        Assert.Equal(34, actual.Length);
        Assert.Matches("^\"[0-9a-f]{32}\"$", actual);
    }

    [Fact]
    public void IfNoneMatch_accepts_a_strong_weak_listed_or_star_etag()
    {
        const string etag = "\"abc\"";
        static bool Match(string etag, string header)
        {
            var context = new DefaultHttpContext();
            context.Request.Headers.IfNoneMatch = header;
            return QueryEndpoints.IfNoneMatch(context.Request, etag);
        }
        Assert.True(Match(etag, "*"));
        Assert.True(Match(etag, " * "));
        Assert.True(Match(etag, "\"abc\""));
        Assert.True(Match(etag, "\"other\", \"abc\""));
        Assert.True(Match(etag, "W/\"abc\""));
        Assert.True(Match(etag, " \"other\" , W/\"abc\" "));
        Assert.False(Match(etag, ""));
        Assert.False(Match(etag, "\"abcd\""));
        Assert.False(Match(etag, "\"a, b\""));
        Assert.False(Match(etag, "W/"));
        Assert.False(Match(etag, "abc"));
    }
}
