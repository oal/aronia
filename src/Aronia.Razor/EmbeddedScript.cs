using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Aronia.AspNetCore;

namespace Aronia.Razor;

/// <summary>
/// A script the package embeds and serves, built from <c>packages/razor</c>: at an address that changes with its content, so a browser
/// keeps it for good.
/// </summary>
internal sealed class EmbeddedScript
{
    private readonly EmbeddedFile _file;

    private readonly string _hash;

    public EmbeddedScript(string name, string path)
    {
        using var stream = typeof(EmbeddedScript).Assembly.GetManifestResourceStream("Aronia.Razor.bundle/" + name)
            ?? throw new InvalidOperationException($"Aronia.Razor has no embedded {name}: its build embeds packages/razor/dist (see AGENTS.md).");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var content = buffer.ToArray();
        _hash = Convert.ToHexStringLower(SHA256.HashData(content))[..16];
        _file = new EmbeddedFile(content, "text/javascript; charset=utf-8", _hash);
        Path = path;
        Url = $"{path}?v={_hash}";
    }

    /// <summary>The badge, the overlay and the bridge to the admin's preview pane.</summary>
    public static EmbeddedScript Overlay { get; } = new("overlay.js", PreviewRules.Path + "/overlay.js");

    public string Path { get; }

    /// <summary>Its address, which changes with its content.</summary>
    public string Url { get; }

    public Task WriteAsync(HttpContext context)
    {
        var response = context.Response;
        response.Headers.CacheControl = context.Request.Query["v"] == _hash ? "public, max-age=31536000, immutable" : "no-cache";
        response.Headers.XContentTypeOptions = "nosniff";
        return _file.WriteAsync(context);
    }
}
