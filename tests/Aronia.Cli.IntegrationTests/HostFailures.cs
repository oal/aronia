using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Aronia.Cli.IntegrationTests;

/// <summary>HTTP handlers that make a real test host look like an older or unreachable one for one question.</summary>
internal static class HostFailures
{
    /// <summary>A catalog without this operation, as a host older than the CLI has.</summary>
    public static Func<HttpMessageHandler, HttpMessageHandler> WithoutOperation(string name) => inner => new WithoutOperationHandler(inner, name);

    /// <summary>A problem for one GET path, as a host refusing the question answers.</summary>
    public static Func<HttpMessageHandler, HttpMessageHandler> Refusing(string pathEnd, HttpStatusCode status, string code, string reason, string detail) =>
        inner => new RefusingHandler(inner, pathEnd, status, code, reason, detail);

    /// <summary>The path not answering at all.</summary>
    public static Func<HttpMessageHandler, HttpMessageHandler> Unreachable(string pathEnd) => inner => new UnreachableHandler(inner, pathEnd);

    /// <summary>The path answering with this JSON body, whatever the host would have said.</summary>
    public static Func<HttpMessageHandler, HttpMessageHandler> Answering(string pathEnd, string json) => inner => new AnsweringHandler(inner, pathEnd, json);

    /// <summary>GET /meta with another Aronia version, as a host of that version answers.</summary>
    public static Func<HttpMessageHandler, HttpMessageHandler> MetaVersion(string version) => inner => new MetaVersionHandler(inner, version);

    private sealed class WithoutOperationHandler(HttpMessageHandler inner, string name) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (request.Method != HttpMethod.Get || request.RequestUri?.AbsolutePath.EndsWith("/operations", StringComparison.Ordinal) != true)
            {
                return response;
            }
            var status = response.StatusCode;
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            response.Dispose();
            var json = JsonNode.Parse(text)!.AsObject();
            if (json["items"] is JsonArray items)
            {
                json["items"] = new JsonArray([.. items.Where(o => (string?)o?["name"] != name).Select(o => o!.DeepClone())]);
            }
            return new HttpResponseMessage(status) { Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json") };
        }
    }

    private sealed class RefusingHandler(HttpMessageHandler inner, string pathEnd, HttpStatusCode status, string code, string reason, string detail) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath.EndsWith(pathEnd, StringComparison.Ordinal) == true)
            {
                var problem = new JsonObject { ["code"] = code, ["reason"] = reason, ["detail"] = detail };
                return Task.FromResult(new HttpResponseMessage(status)
                {
                    Content = new StringContent(problem.ToJsonString(), Encoding.UTF8, "application/problem+json"),
                });
            }
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class UnreachableHandler(HttpMessageHandler inner, string pathEnd) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath.EndsWith(pathEnd, StringComparison.Ordinal) == true
                ? throw new HttpRequestException("The host didn't answer.")
                : base.SendAsync(request, cancellationToken);
    }

    private sealed class AnsweringHandler(HttpMessageHandler inner, string pathEnd, string json) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath.EndsWith(pathEnd, StringComparison.Ordinal) == true
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                })
                : base.SendAsync(request, cancellationToken);
    }

    private sealed class MetaVersionHandler(HttpMessageHandler inner, string version) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (request.Method != HttpMethod.Get || request.RequestUri?.AbsolutePath.EndsWith("/meta", StringComparison.Ordinal) != true)
            {
                return response;
            }
            var status = response.StatusCode;
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            response.Dispose();
            var json = JsonNode.Parse(text)!.AsObject();
            json["version"] = version;
            return new HttpResponseMessage(status) { Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json") };
        }
    }
}
