using System.IO.Compression;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Aronia.AspNetCore;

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
