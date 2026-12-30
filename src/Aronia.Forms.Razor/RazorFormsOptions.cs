using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Hosting;

namespace Aronia.Forms.Razor;

/// <summary>
/// Where a host that serves the site alone sends form submissions, and how long it waits. The forwarding address and
/// token bind from <c>Aronia:Forms:Forward</c> (<c>Url</c> and <c>Token</c>); the token is a service token with the
/// scope <c>forms:submit</c>. A host with the CMS sends in process and needs none of it.
/// </summary>
public sealed class RazorFormsOptions
{
    /// <summary>The most the site waits for the CMS, which is also the default.</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The section binding <c>Url</c>, <c>Token</c> and <c>Timeout</c>.</summary>
    public const string Section = "Aronia:Forms:Forward";

    /// <summary>The CMS's origin, such as <c>https://cms.example.com</c>.</summary>
    public string? Url { get; set; }

    /// <summary>A service token whose scope is <c>forms:submit</c>.</summary>
    public string? Token { get; set; }

    /// <summary>How long the site waits for the CMS; ten seconds at most.</summary>
    public TimeSpan Timeout { get; set; } = MaxTimeout;
}

internal sealed class RazorFormsOptionsValidator(AroniaHostSettings host) : IValidateOptions<RazorFormsOptions>
{
    public ValidateOptionsResult Validate(string? name, RazorFormsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        const string Section = RazorFormsOptions.Section;
        var url = string.IsNullOrWhiteSpace(options.Url) ? null : options.Url.Trim();
        var token = string.IsNullOrWhiteSpace(options.Token) ? null : options.Token.Trim();
        if (url is not null || token is not null)
        {
            if (!host.Value.SiteOnly)
            {
                failures.Add($"{Section} is for a host that serves the site alone (Aronia:Roles=site): this one has the CMS and takes forms in process. Remove it.");
            }
            if (url is null)
            {
                failures.Add($"{Section}:Url is required with {Section}:Token: give the CMS's origin, such as https://cms.example.com.");
            }
            else if (SiteOrigins.ParseOrigin(url) is null)
            {
                failures.Add($"{Section}:Url isn't an origin: give the CMS's scheme and host, such as https://cms.example.com.");
            }
            if (token is null)
            {
                failures.Add($"{Section}:Token is required with {Section}:Url: a service token with the scope forms:submit.");
            }
            else if (token.Any(c => c is <= ' ' or > '~'))
            {
                failures.Add($"{Section}:Token has a character no token has.");
            }
        }
        if (options.Timeout <= TimeSpan.Zero || options.Timeout > RazorFormsOptions.MaxTimeout)
        {
            failures.Add($"{Section}:Timeout is {options.Timeout}; use more than zero and at most 10 seconds.");
        }
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>Tells the host which forwarding connections may be plain HTTP where private targets are allowed.</summary>
internal sealed class FormForwardConnections(IOptions<RazorFormsOptions> options) : IUnencryptedConnections
{
    public IEnumerable<UnencryptedConnection> Find() =>
        UnencryptedConnection.OfUrl($"{RazorFormsOptions.Section}:Url", options.Value.Url, siteOnly: true);
}
