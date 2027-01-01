using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Net.Http.Headers;

namespace Aronia.AspNetCore;

/// <summary>Reads embedded resources under a logical prefix and turns each into a served <see cref="EmbeddedFile"/>.</summary>
internal static class EmbeddedFileLoader
{
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    /// <summary>The assembly's embedded resources whose logical name starts with <c>{prefix}/</c>, keyed by the path after the prefix, with '/' separators.</summary>
    public static IEnumerable<(string Path, byte[] Content)> Read(Assembly assembly, string prefix)
    {
        var full = prefix.TrimEnd('/') + "/";
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(full, StringComparison.Ordinal))
            {
                continue;
            }
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            yield return (name[full.Length..].Replace('\\', '/'), buffer.ToArray());
        }
    }

    /// <summary>The response content type for a file path, with a charset for text.</summary>
    public static string ContentTypeOf(string path)
    {
        var type = ContentTypes.TryGetContentType(path, out var known) ? known : "application/octet-stream";
        return type.StartsWith("text/", StringComparison.Ordinal) || type is "application/javascript" or "text/javascript"
            ? type + "; charset=utf-8"
            : type;
    }

    /// <summary>An in-memory file with its content type and 32-character content hash as its ETag.</summary>
    public static EmbeddedFile Create(string path, byte[] content) =>
        new(content, ContentTypeOf(path), Convert.ToHexStringLower(SHA256.HashData(content))[..32]);
}

/// <summary>
/// A file a package embeds and serves (the admin's bundle, the Razor site's scripts), kept in memory. Text is compressed with
/// Brotli once, here, and sent so to requests that accept <c>br</c>, with an ETag of its own; fonts and images are already compressed.
/// </summary>
internal sealed class EmbeddedFile
{
    private readonly byte[] _content;

    private readonly byte[]? _compressed;

    private readonly string _contentType;

    private readonly string _hash;

    public EmbeddedFile(byte[] content, string contentType, string hash)
    {
        _content = content;
        _contentType = contentType;
        _hash = hash;
        if (contentType.StartsWith("text/", StringComparison.Ordinal))
        {
            using var buffer = new MemoryStream();
            using (var brotli = new BrotliStream(buffer, CompressionLevel.Optimal))
            {
                brotli.Write(content);
            }
            _compressed = buffer.ToArray();
        }
    }

    /// <summary>Answers a GET or HEAD with the file, or 304 when the request has it. The other headers (caching, hardening) are the caller's.</summary>
    public async Task WriteAsync(HttpContext context)
    {
        var (request, response) = (context.Request.GetTypedHeaders(), context.Response);
        var (content, etag) = (_content, $"\"{_hash}\"");
        if (_compressed is not null)
        {
            response.Headers.Append(HeaderNames.Vary, HeaderNames.AcceptEncoding);
            if (request.AcceptEncoding.Any(e => e.Value.Equals("br", StringComparison.OrdinalIgnoreCase) && e.Quality != 0))
            {
                (content, etag) = (_compressed, $"\"{_hash}-br\"");
                response.Headers.ContentEncoding = "br";
            }
        }
        response.Headers.ETag = etag;
        // A cache that keeps both forms asks with both ETags.
        if (request.IfNoneMatch.Any(t => t.Compare(new EntityTagHeaderValue(etag), useStrongComparison: false)))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }
        response.ContentType = _contentType;
        response.ContentLength = content.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await response.Body.WriteAsync(content, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
