using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;

namespace Aronia.Razor;

/// <summary>
/// A script the package embeds and serves, built from <c>packages/razor</c>: at an address that changes with its content, so a browser
/// keeps it for good.
/// </summary>
internal sealed class EmbeddedScript
{
    private readonly byte[] _content;

    private readonly string _hash;

    public EmbeddedScript(string name, string path)
    {
        using var stream = typeof(EmbeddedScript).Assembly.GetManifestResourceStream("Aronia.Razor.bundle/" + name)
            ?? throw new InvalidOperationException($"Aronia.Razor has no embedded {name}: its build embeds packages/razor/dist (see AGENTS.md).");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        _content = buffer.ToArray();
        _hash = Convert.ToHexStringLower(SHA256.HashData(_content))[..16];
        Path = path;
        Url = $"{path}?v={_hash}";
    }

    /// <summary>The badge, the overlay and the bridge to the admin's preview pane.</summary>
    public static EmbeddedScript Overlay { get; } = new("overlay.js", PreviewRules.Path + "/overlay.js");

    public string Path { get; }

    /// <summary>Its address, which changes with its content.</summary>
    public string Url { get; }

    public async Task WriteAsync(HttpContext context)
    {
        var response = context.Response;
        response.Headers.CacheControl = context.Request.Query["v"] == _hash ? "public, max-age=31536000, immutable" : "no-cache";
        response.Headers.ETag = $"\"{_hash}\"";
        response.Headers.XContentTypeOptions = "nosniff";
        if (context.Request.Headers.IfNoneMatch == response.Headers.ETag)
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }
        response.ContentType = "text/javascript; charset=utf-8";
        response.ContentLength = _content.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await response.Body.WriteAsync(_content, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
