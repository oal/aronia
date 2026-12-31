using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Hosting;

namespace Aronia.Forms.Razor;

internal sealed class RazorFormsOptionsValidator(AroniaHostSettings host) : IValidateOptions<RazorFormsOptions>
{
    public ValidateOptionsResult Validate(string? name, RazorFormsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Forward);
        var failures = new List<string>();
        const string Section = RazorFormsOptions.Section;
        var url = string.IsNullOrWhiteSpace(options.Forward.Url) ? null : options.Forward.Url.Trim();
        var token = string.IsNullOrWhiteSpace(options.Forward.Token) ? null : options.Forward.Token.Trim();
        if (url is not null || token is not null)
        {
            if (!host.Value.SiteOnly)
            {
                failures.Add($"{Section}:Forward is for a host that serves the site alone (Aronia:Roles=site): this one has the CMS and takes forms in process. Remove it.");
            }
            if (url is null)
            {
                failures.Add($"{Section}:Forward:Url is required with {Section}:Forward:Token: give the CMS's origin, such as https://cms.example.com.");
            }
            else if (SiteOrigins.ParseOrigin(url) is null)
            {
                failures.Add($"{Section}:Forward:Url isn't an origin: give the CMS's scheme and host, such as https://cms.example.com.");
            }
            if (token is null)
            {
                failures.Add($"{Section}:Forward:Token is required with {Section}:Forward:Url: a service token with the scope forms:submit.");
            }
            else if (token.Any(c => c is <= ' ' or > '~'))
            {
                failures.Add($"{Section}:Forward:Token has a character no token has.");
            }
        }
        if (options.Forward.Timeout <= TimeSpan.Zero || options.Forward.Timeout > RazorFormsOptions.MaxTimeout)
        {
            failures.Add($"{Section}:Forward:Timeout is {options.Forward.Timeout}; use more than zero and at most 10 seconds.");
        }
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
