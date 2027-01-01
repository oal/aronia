using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Identity;
using Aronia.Operations.Users;

namespace Aronia.Admin;

/// <summary><c>Aronia:Admin</c>: what the review UI needs to know from the host.</summary>
public sealed class AroniaAdminOptions
{
    public const string Section = "Aronia:Admin";

    /// <summary>
    /// The origin people open the admin at (<c>https://cms.example.com</c>), which the preview check names so a front
    /// end's overlay talks to the admin's preview pane there only; without it, the origin of <c>Aronia:Identity:Issuer</c>
    /// (the request's own in development, where the issuer may be left out).
    /// </summary>
    public string? Origin { get; set; }

    /// <summary>A preview template's origin (<c>https://www.example.com</c>), which the admin's page may frame; null when it isn't an absolute URL with <c>{token}</c>.</summary>
    internal static string? FrameOriginOf(string? previewUrl) =>
        previewUrl is { Length: > 0 } && previewUrl.Contains("{token}", StringComparison.Ordinal) &&
        Uri.TryCreate(previewUrl.Replace("{token}", "t", StringComparison.Ordinal), UriKind.Absolute, out var uri)
            ? OriginOf(uri)
            : null;

    /// <summary>
    /// An http(s) URL's origin as a browser serializes it (<c>event.origin</c>, CSP sources): scheme, host in ASCII
    /// (punycode, <see cref="Uri.IdnHost"/>; an IPv6 address in brackets) and the port unless it is the scheme's default;
    /// never user info or a path. Null for any other scheme.
    /// </summary>
    internal static string? OriginOf(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("https" or "http") || uri.IdnHost.Length == 0)
        {
            return null;
        }
        var host = uri.HostNameType == UriHostNameType.IPv6 && !uri.IdnHost.StartsWith('[') ? $"[{uri.IdnHost}]" : uri.IdnHost.ToLowerInvariant();
        return uri.IsDefaultPort ? $"{uri.Scheme}://{host}" : $"{uri.Scheme}://{host}:{uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
    }
}

/// <summary>Checks <c>Aronia:Admin</c> at startup (docs/spec/02-architecture.md).</summary>
internal sealed class AroniaAdminOptionsValidator : IValidateOptions<AroniaAdminOptions>
{
    public ValidateOptionsResult Validate(string? name, AroniaAdminOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.Origin is { Length: > 0 } origin && (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || AroniaAdminOptions.OriginOf(uri) is null))
        {
            failures.Add($"Aronia:Admin:Origin is '{origin}'; use an absolute http(s) origin such as https://cms.example.com.");
        }
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>The origin people open the admin at: <see cref="AroniaAdminOptions.Origin"/>, else the issuer.</summary>
internal sealed class AdminCmsOrigin(IOptions<AroniaAdminOptions> options, IOptions<AroniaIdentityOptions> identity) : ICmsOrigin
{
    public string? Configured => options.Value.Origin is { Length: > 0 } origin ? origin : Issuer;

    public string? Issuer => identity.Value.Issuer;
}

/// <summary>The admin's origin for the preview handshake: the configured one, else the request's own (a site-only host's admin is elsewhere).</summary>
internal sealed class AdminPreviewOrigin(ICmsOrigin cms, IOptions<AroniaHostOptions> host) : IPreviewAdminOrigin
{
    public string? Of(HttpContext context)
    {
        var configured = cms.Configured ?? (host.Value.SiteOnly ? null : IdentityUrls.IssuerOf(context));
        return Uri.TryCreate(configured, UriKind.Absolute, out var uri) ? AroniaAdminOptions.OriginOf(uri) : null;
    }
}

public static class AdminBuilderExtensions
{
    /// <summary>
    /// Adds the review and approval web UI (docs/spec/09-security.md#approvals, ADR 0024): the static bundle at
    /// <c>/admin</c>, mapped by <c>MapAronia()</c>, where the approval URLs the CLI, MCP and problems give
    /// (<c>/admin/changesets/{id}</c>, <c>/admin/schema/plans/{hash}</c>) open. It signs people in through the host's
    /// own pages and calls the Authoring API with session-bound tokens (ADR 0025), so it adds <c>AddIdentity()</c>.
    /// </summary>
    public static AroniaBuilder AddAdmin(this AroniaBuilder builder, Action<AroniaAdminOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddIdentity();
        var options = builder.Services.AddOptions<AroniaAdminOptions>()
            .BindResumable(AroniaAdminOptions.Section, static (configuration, options) => configuration.Bind(options))
            .ValidateOnStart();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AroniaAdminOptions>, AroniaAdminOptionsValidator>());
        if (configure is not null)
        {
            options.Configure(configure);
        }
        AdminExtensionDeclarations.For(builder.Services);
        builder.Services.AddOptions<AdminExtensionValidationOptions>().ValidateOnStart();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AdminExtensionValidationOptions>, AdminExtensionRegistryValidator>());
        builder.Services.TryAddSingleton<AdminExtensionRegistry>();
        builder.Services.TryAddSingleton(_ => AdminBundle.Load());
        builder.Services.Replace(ServiceDescriptor.Singleton<ICmsOrigin, AdminCmsOrigin>());
        builder.Services.TryAddSingleton<IPreviewAdminOrigin, AdminPreviewOrigin>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<Aronia.Webhooks.IAroniaStartupTask, AdminPreviewOriginCheck>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<Aronia.Webhooks.IAroniaStartupTask, AdminExtensionCheck>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaEndpoints, AdminEndpoints>());
        return builder;
    }
}

/// <summary>The embedded build of <c>packages/admin</c>: its index page and its hashed assets, read once.</summary>
internal sealed class AdminBundle
{
    private const string Prefix = "Aronia.Admin.bundle/";

    public required string Index { get; init; }

    /// <summary>The base64 SHA-256 of the inline import map script's exact contents, for script-src, or null when the index has none.</summary>
    public string? ImportMapHash { get; init; }

    public required IReadOnlyDictionary<string, EmbeddedFile> Assets { get; init; }

    public static AdminBundle Load()
    {
        var assembly = typeof(AdminBundle).Assembly;
        string? index = null;
        var assets = new Dictionary<string, EmbeddedFile>(StringComparer.Ordinal);
        foreach (var (path, bytes) in EmbeddedFileLoader.Read(assembly, Prefix))
        {
            if (path == "index.html")
            {
                index = Encoding.UTF8.GetString(bytes);
                continue;
            }
            assets[path] = EmbeddedFileLoader.Create(path, bytes);
        }
        var page = index ?? throw new InvalidOperationException("Aronia.Admin has no embedded bundle: its build embeds packages/admin/dist (see AGENTS.md).");
        return new AdminBundle
        {
            Index = page,
            ImportMapHash = ImportMapHashOf(page),
            Assets = assets,
        };
    }

    /// <summary>
    /// The base64 SHA-256 of the contents of the page's inline <c>&lt;script type="importmap"&gt;</c>, or null when it has none.
    /// It comes from the embedded index only, never from configuration.
    /// </summary>
    public static string? ImportMapHashOf(string index)
    {
        const string script = "<script";
        var position = 0;
        while ((position = index.IndexOf(script, position, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var tagEnd = index.IndexOf('>', position + script.Length);
            if (tagEnd < 0)
            {
                return null;
            }
            var tag = index[position..(tagEnd + 1)];
            if (tag.Contains("type=\"importmap\"", StringComparison.OrdinalIgnoreCase) || tag.Contains("type='importmap'", StringComparison.OrdinalIgnoreCase))
            {
                var contentStart = tagEnd + 1;
                var contentEnd = index.IndexOf("</script>", contentStart, StringComparison.OrdinalIgnoreCase);
                if (contentEnd < contentStart)
                {
                    return null;
                }
                var contents = index[contentStart..contentEnd];
                return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(contents)));
            }
            position = tagEnd + 1;
        }
        return null;
    }
}

/// <summary>
/// What the page reads from its config meta tag: the shipped UI languages (<see cref="UiLanguages.All"/>) and, when
/// <c>AddAssistant()</c> was called and the assistant is on, its models and whether a budget applies. Each site's preview
/// address comes from <c>sites.list</c>.
/// </summary>
internal sealed record AdminPageConfig(IReadOnlyList<string> Languages)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AdminAssistantConfig? Assistant { get; init; }

    /// <summary>Whether presence and the live stream are on (<c>Aronia:Live:Enabled</c>).</summary>
    public bool Live { get; init; } = true;

    /// <summary>The media types besides images that <c>uploads.file</c> gives a thumbnail of (<see cref="Aronia.Media.IThumbnailer"/>).</summary>
    public IReadOnlyCollection<string> Thumbnails { get; init; } = [];

    /// <summary>The admin extensions by name, with their API version, base URL, script, styles and editors; absent when there are none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, AdminExtensionConfig>? Extensions { get; init; }
}

/// <summary>An admin extension as the page's config names it (docs/spec/13-admin.md#extensions).</summary>
internal sealed record AdminExtensionConfig(int Api, string Base, string Script, IReadOnlyList<string> Styles, IReadOnlyList<string> Editors)
{
    /// <summary>The section it adds, with its titles by UI language, icon and showing operations; absent when it has none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AdminSectionConfig? Section { get; init; }
}

/// <summary>A section an admin extension adds, as the page's config names it.</summary>
internal sealed record AdminSectionConfig(IReadOnlyDictionary<string, string> Titles, string Icon, IReadOnlyList<string> Operations);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AdminPageConfig))]
internal sealed partial class AdminJsonContext : JsonSerializerContext;

/// <summary>
/// <c>/admin</c>: hashed files under <c>/admin/static/</c> (cached for a year, immutable), and the index page for every
/// other path under <c>/admin/</c> (the router's pages; never cached), with the auth pages' hardening: a CSP allowing only
/// this origin's scripts, styles, connections and media (no inline script: the host's settings go in a meta tag), images from
/// the sites' origins besides its own (each site's favicon, its mark), frames from the sites' preview origins only (the
/// preview pane; none when no site has a preview), <c>frame-ancestors 'none'</c>, <c>nosniff</c> and no referrer.
/// </summary>
internal sealed class AdminEndpoints : IAroniaEndpoints
{
    public AroniaEndpointsKind Kind => AroniaEndpointsKind.Admin;

    private const string PolicyToImages = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:";

    // Video and audio come only from the admin's own origin: the signed uploads.link address is always relative and on it,
    // even when Aronia:Media:BaseUrl puts public asset URLs on another origin (09: web hardening).
    private const string PolicyAfterImages = "; media-src 'self'; connect-src 'self'; font-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";

    /// <summary>The page's Content-Security-Policy (docs/spec/09-security.md#web-hardening-on-by-default), without sites' origins.</summary>
    public const string ContentSecurityPolicy = PolicyToImages + PolicyAfterImages;

    /// <summary>
    /// The policy with the sites' origins in <c>img-src</c> (their favicons), <c>frame-src</c> for the sites' preview
    /// origins when there are any, and the hash of the page's inline import map script when the embedded index has one.
    /// Nothing else changes, and <c>'unsafe-inline'</c> is never added.
    /// </summary>
    public static string ContentSecurityPolicyFor(IReadOnlyList<string> imageOrigins, IReadOnlyList<string> frameOrigins, string? importMapHash = null) =>
        (string.IsNullOrEmpty(importMapHash)
            ? PolicyToImages
            : PolicyToImages.Replace("script-src 'self'", $"script-src 'self' 'sha256-{importMapHash}'", StringComparison.Ordinal))
        + string.Concat(imageOrigins.Select(o => " " + o)) + PolicyAfterImages +
        (frameOrigins.Count == 0 ? "" : $"; frame-src {string.Join(' ', frameOrigins)}");

    private const string ConfigPlaceholder = "<meta name=\"aronia-config\" content=\"{}\" />";

    public void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapMethods("/admin/static/{**file}", ["GET", "HEAD"], AssetAsync).ExcludeFromDescription();
        endpoints.MapMethods("/admin/{**path}", ["GET", "HEAD"], PageAsync).ExcludeFromDescription();
    }

    /// <summary>
    /// Every served site's preview origins (each locale's, with a host per locale): a site the host renders on the CMS's
    /// own address previews on the request's origin.
    /// </summary>
    private static List<string> PreviewOriginsOf(HttpContext context)
    {
        var sites = context.RequestServices.GetRequiredService<SiteOrigins>();
        var here = $"{context.Request.Scheme}://{context.Request.Host}";
        return [.. context.RequestServices.GetRequiredService<Aronia.Schema.SchemaRegistry>().ServedSites
            .SelectMany(s => sites.AddressOf(s.Id).Previews(s.Locales).Values)
            .Select(t => AroniaAdminOptions.FrameOriginOf(t.StartsWith('/') ? here + t : t))
            .OfType<string>().Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Every served site's origins, where the admin loads its favicon from: the site's and, with a host per locale, each
    /// locale's; as origins (scheme, punycode host and port), never a path or a wildcard.
    /// </summary>
    private static List<string> SiteOriginsOf(HttpContext context)
    {
        var sites = context.RequestServices.GetRequiredService<SiteOrigins>();
        return [.. context.RequestServices.GetRequiredService<Aronia.Schema.SchemaRegistry>().ServedSites
            .SelectMany(s =>
            {
                var address = sites.AddressOf(s.Id);
                return address.Origins(s.Locales).Values.Prepend(address.Origin);
            })
            .Select(o => Uri.TryCreate(o, UriKind.Absolute, out var uri) ? AroniaAdminOptions.OriginOf(uri) : null)
            .OfType<string>().Distinct(StringComparer.Ordinal)];
    }

    private static void Harden(HttpContext context, AdminBundle bundle)
    {
        var response = context.Response;
        response.Headers.ContentSecurityPolicy = ContentSecurityPolicyFor(SiteOriginsOf(context), PreviewOriginsOf(context), bundle.ImportMapHash);
        response.Headers.XFrameOptions = "DENY";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
    }

    private static async Task AssetAsync(HttpContext context)
    {
        var bundle = context.RequestServices.GetRequiredService<AdminBundle>();
        var file = context.Request.RouteValues["file"] as string ?? "";
        Harden(context, bundle);
        if (file.StartsWith("ext/", StringComparison.Ordinal))
        {
            // Extension files are served from their embedded build, case-sensitively; extension.json isn't served.
            var rest = file["ext/".Length..];
            var slash = rest.IndexOf('/');
            EmbeddedFile? extensionFile = null;
            if (slash > 0 && slash < rest.Length - 1
                && context.RequestServices.GetRequiredService<AdminExtensionRegistry>().TryGetFile(rest[..slash], rest[(slash + 1)..], out var found))
            {
                extensionFile = found;
            }
            if (extensionFile is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                context.Response.Headers.CacheControl = "no-store";
                return;
            }
            context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            await extensionFile.WriteAsync(context).ConfigureAwait(false);
            return;
        }
        if (!bundle.Assets.TryGetValue("static/" + file, out var asset))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            context.Response.Headers.CacheControl = "no-store";
            return;
        }
        context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        await asset.WriteAsync(context).ConfigureAwait(false);
    }

    private static async Task PageAsync(HttpContext context)
    {
        if (!context.Request.Path.Value!.EndsWith('/') && context.Request.Path.Value.Equals("/admin", StringComparison.OrdinalIgnoreCase))
        {
            // The router's base is /admin/: relative paths resolve under it.
            context.Response.StatusCode = StatusCodes.Status302Found;
            context.Response.Headers.Location = $"{context.Request.PathBase}/admin/";
            return;
        }
        var bundle = context.RequestServices.GetRequiredService<AdminBundle>();
        var assistant = context.RequestServices.GetService<IAdminAssistantInfo>() is { } info ? await info.ForAdminAsync(context.RequestAborted).ConfigureAwait(false) : null;
        var live = context.RequestServices.GetRequiredService<Aronia.Live.LiveOptions>().Enabled;
        var thumbnails = context.RequestServices.GetService<Aronia.Media.IImageProcessor>() is null ? []
            : context.RequestServices.GetService<Aronia.Media.IThumbnailer>()?.MediaTypes ?? [];
        var registry = context.RequestServices.GetRequiredService<AdminExtensionRegistry>();
        var extensions = registry.Extensions.Count == 0
            ? null
            : registry.Extensions.ToDictionary(
                extension => extension.Name,
                extension => new AdminExtensionConfig(extension.Api, $"/admin/static/ext/{extension.Name}/", extension.Script, extension.Styles, extension.Editors)
                {
                    Section = extension.Section is { } section ? new AdminSectionConfig(section.Titles, section.Icon, section.Operations) : null,
                },
                StringComparer.Ordinal);
        var config = JsonSerializer.Serialize(new AdminPageConfig(UiLanguages.All) { Assistant = assistant, Live = live, Thumbnails = thumbnails, Extensions = extensions }, AdminJsonContext.Default.AdminPageConfig);
        var html = bundle.Index.Replace(ConfigPlaceholder, $"<meta name=\"aronia-config\" content=\"{WebUtility.HtmlEncode(config)}\" />", StringComparison.Ordinal);
        Harden(context, bundle);
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "text/html; charset=utf-8";
        var bytes = Encoding.UTF8.GetBytes(html);
        context.Response.ContentLength = bytes.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
