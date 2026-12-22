using Aronia.Webhooks;

namespace Aronia.Core.Tests;

/// <summary>What a disabled webhook's reason keeps of the last attempt's error for an actor that withholds personal data.</summary>
public sealed class WebhookReasonTests
{
    [Fact]
    public void A_disabled_webhooks_reason_keeps_only_an_error_that_is_the_cores_own()
    {
        string Shown(string reason) => WebhookRules.WithOwnErrorOnly(reason, "WITHHELD");
        string Disabled(string error) => WebhookRules.Disabled(20, TimeSpan.FromDays(1), error);

        foreach (var own in new[]
        {
            "Disabled through the API.", "The site 'docs' it was filtered to was removed.", "restored from prod (production); adopted by user:1",
            Disabled("HTTP 500"), "Disabled after 20 failed attempts in a row (the last: HTTP 500).",
        })
        {
            Assert.Equal(own, Shown(own));
        }
        foreach (var error in new[]
        {
            "Received an invalid status line: 'kari@example.com'.", "HTTP 500 kari@example.com", "HTTP 500\n", "kari@example.com\nHTTP 500", "kari@example.com).",
            "kari@example.com (the last: HTTP 500).", "",
        })
        {
            Assert.Equal(Disabled("WITHHELD"), Shown(Disabled(error)));
        }
        Assert.Equal("WITHHELD", Shown("Disabled after kari@example.com"));
    }
}
