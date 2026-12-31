namespace Aronia.Forms.Razor;

/// <summary>Where a host that serves the site alone sends form submissions (<c>Aronia:Forms:Forward</c>).</summary>
public sealed class RazorFormsForwardOptions
{
    /// <summary>The CMS's origin, such as <c>https://cms.example.com</c>.</summary>
    public string? Url { get; set; }

    /// <summary>A service token whose scope is <c>forms:submit</c>.</summary>
    public string? Token { get; set; }

    /// <summary>How long the site waits for the CMS; ten seconds at most.</summary>
    public TimeSpan Timeout { get; set; } = RazorFormsOptions.MaxTimeout;
}
