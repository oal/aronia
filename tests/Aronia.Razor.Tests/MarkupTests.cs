using System.Text;

namespace Aronia.Razor.Tests;

/// <summary>The structured-data placeholder is replaced without corrupting the page.</summary>
public sealed class MarkupTests
{
    private static byte[] Page(int size)
    {
        var body = new StringBuilder(size);
        for (var i = 0; i < size; i++)
        {
            body.Append((char)('a' + (i % 26)));
        }
        return Encoding.UTF8.GetBytes($"<!DOCTYPE html><html><head>{SiteHead.StructuredData}</head><body>{body}</body></html>");
    }

    [Theory]
    [InlineData("")]
    [InlineData("<script type=\"application/ld+json\">{\"@type\":\"WebPage\"}</script>")]
    [InlineData("<script type=\"application/ld+json\">{\"@type\":\"WebPage\",\"name\":\"a longer script that grows the page past its buffer, with å and <b>\"}</script>")]
    public void Replacing_the_structured_data_in_a_stream_matches_the_immutable_overload(string script)
    {
        foreach (var size in new[] { 300, 1_000, 20_000 })
        {
            var bytes = Page(size);
            var expected = Markup.WithStructuredData(bytes, script).ToArray();
            foreach (var chunk in new[] { 1, 7, 100 })
            {
                using var stream = new MemoryStream();
                for (var at = 0; at < bytes.Length; at += chunk)
                {
                    stream.Write(bytes, at, Math.Min(chunk, bytes.Length - at));
                }
                var actual = Markup.WithStructuredData(stream, script).ToArray();
                Assert.Equal(expected, actual);
                Assert.Equal(actual.Length, stream.Length);
                Assert.EndsWith("</html>", Encoding.UTF8.GetString(actual), StringComparison.Ordinal);
                Assert.Equal(-1, Array.IndexOf(actual, (byte)0));
            }
            // A stream with no spare capacity makes the replacement allocate a new array.
            using var exact = new MemoryStream(bytes.Length);
            exact.Write(bytes);
            Assert.Equal(expected, Markup.WithStructuredData(exact, script).ToArray());
        }
    }
}
