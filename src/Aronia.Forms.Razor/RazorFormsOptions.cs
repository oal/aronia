namespace Aronia.Forms.Razor;

/// <summary>
/// The options of <c>AddRazorForms()</c>. The CMS connection a site-only host sends through is
/// <see cref="Forward"/> (under <c>Aronia:Forms:Forward</c>): <c>Url</c> and <c>Token</c>, a service token with the
/// scope <c>forms:submit</c>, and <c>Timeout</c>, at most ten seconds. A host with the CMS sends in process and
/// needs none of it.
/// </summary>
public sealed class RazorFormsOptions
{
    /// <summary>The section the options bind from.</summary>
    public const string Section = "Aronia:Forms";

    /// <summary>The most the site waits for the CMS, which is also the default.</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Where a host that serves the site alone sends submissions, and how long it waits.</summary>
    public RazorFormsForwardOptions Forward { get; set; } = new();
}
