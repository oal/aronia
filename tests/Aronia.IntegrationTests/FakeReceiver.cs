using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aronia.IntegrationTests;

/// <summary>A webhook receiver on a loopback port: records each request's headers and body, and answers with <see cref="Status"/>.</summary>
internal sealed class FakeReceiver : IAsyncDisposable
{
    private readonly WebApplication _app;

    private FakeReceiver(WebApplication app, Uri address)
    {
        _app = app;
        Address = address;
    }

    public Uri Address { get; }

    public string Url(string path = "hook") => new Uri(Address, path).ToString();

    /// <summary>The status code the next requests get (default 204).</summary>
    public int Status { get; set; } = 204;

    public ConcurrentQueue<Received> Requests { get; } = new();

    /// <summary>When set, answers every request in its place (after recording it).</summary>
    public Func<HttpContext, Task>? Respond { get; set; }

    public sealed record Received(string Path, IReadOnlyDictionary<string, string> Headers, string Body);

    public static async Task<FakeReceiver> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(["--hostBuilder:reloadConfigOnChange=false"]);
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(System.Net.IPAddress.Loopback, 0));
        var app = builder.Build();
        FakeReceiver? receiver = null;
        app.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync();
            receiver!.Requests.Enqueue(new Received(context.Request.Path, context.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString()), body));
            if (receiver.Respond is { } respond)
            {
                await respond(context);
                return;
            }
            context.Response.StatusCode = receiver.Status;
            // Writing a body to a 204, even an empty one, makes Kestrel throw, so it answers and then drops the connection: a
            // delivery the sender puts on that connection before it notices fails, and its retry waits for the fake clock.
            if (receiver.Status >= 400)
            {
                await context.Response.WriteAsync("nope");
            }
        });
        await app.StartAsync();
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        receiver = new FakeReceiver(app, address);
        return receiver;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
