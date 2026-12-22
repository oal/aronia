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
}
