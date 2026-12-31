using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Aronia.AspNetCore;

namespace Aronia.Forms.Razor;

/// <summary>The script that sends a form without loading the page again: one file, at an address that changes with its content.</summary>
internal sealed class EmbeddedFormsScript
{
    private readonly EmbeddedFile _file;
    private readonly string _hash;

    private EmbeddedFormsScript()
    {
        using var stream = typeof(EmbeddedFormsScript).Assembly.GetManifestResourceStream("Aronia.Forms.Razor.bundle/forms.js")
            ?? throw new InvalidOperationException("Aronia.Forms.Razor has no embedded forms.js: its build embeds packages/razor/dist (see AGENTS.md).");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var content = buffer.ToArray();
        _hash = Convert.ToHexStringLower(SHA256.HashData(content))[..16];
        _file = new EmbeddedFile(content, "text/javascript; charset=utf-8", _hash);
    }

    public static EmbeddedFormsScript File { get; } = new();

    public const string Path = "/__aronia/forms.js";

    /// <summary>Its address, which changes with its content.</summary>
    public string Url => $"{Path}?v={_hash}";

    public Task WriteAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var response = context.Response;
        response.Headers.CacheControl = context.Request.Query["v"] == _hash ? "public, max-age=31536000, immutable" : "no-cache";
        response.Headers.XContentTypeOptions = "nosniff";
        return _file.WriteAsync(context);
    }
}
