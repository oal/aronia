using Aronia.Webhooks;

namespace Aronia.Core.Tests;

/// <summary>What a delivery's record says of stored headers that can't be sent, and that only the core's own text is taken for it.</summary>
public sealed class WebhookHeaderTests
{
    [Fact]
    public void Only_the_cores_own_whole_text_says_that_nothing_was_sent()
    {
        var error = WebhookRules.Unsendable(["X-Key", "X-Other\n"]);
        Assert.Contains("'X-Key', 'X-Other?'", error, StringComparison.Ordinal);
        Assert.True(WebhookRules.IsUnsendable(error));
        Assert.True(WebhookRules.IsUnsendable(WebhookRules.Unsendable(["X-Key"])));
        foreach (var other in new[] { error + "\n", error + " kari@example.com", "The answer was: " + error, error.Replace("X-Key", "kari@example.com", StringComparison.Ordinal), "Not sent: kari@example.com" })
        {
            Assert.False(WebhookRules.IsUnsendable(other), other);
        }
    }

    [Fact]
    public void A_disabled_webhooks_reason_keeps_only_an_error_that_is_the_cores_own()
    {
        string Shown(string reason) => WebhookRules.WithOwnErrorOnly(reason, "WITHHELD");
        string Disabled(string error) => WebhookRules.Disabled(20, TimeSpan.FromDays(1), error);

        foreach (var own in new[]
        {
            "Disabled through the API.", "The site 'docs' it was filtered to was removed.", "restored from prod (production); adopted by user:1",
            Disabled("HTTP 500"), Disabled("HTTP 401" + WebhookRules.LeftOut(["X-Key\n", "Allow"])), Disabled(WebhookRules.Unsendable(["X-Key"])),
            "Disabled after 20 failed attempts in a row (the last: HTTP 500).",
        })
        {
            Assert.Equal(own, Shown(own));
        }
        foreach (var error in new[]
        {
            "Received an invalid status line: 'kari@example.com'.", "HTTP 500 kari@example.com", "HTTP 500\n", "kari@example.com\nHTTP 500", "kari@example.com).",
            "kari@example.com (the last: HTTP 500).", "kari@example.com" + WebhookRules.LeftOut(["X-Key"]), "",
        })
        {
            Assert.Equal(Disabled("WITHHELD"), Shown(Disabled(error)));
        }
        Assert.Equal("WITHHELD", Shown("Disabled after kari@example.com"));
    }
}
