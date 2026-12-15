using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Operations;

namespace Aronia.Testing;

/// <summary>Test seams on how the Authoring API signs requests in.</summary>
public static class TestActors
{
    /// <summary>
    /// Changes the actor every Authoring API request signs in as, after the host's own sign-in: for tests that need an actor
    /// no token can produce over HTTP (the admin assistant's, which only <c>Aronia.Assistant</c> builds). Call it in the
    /// host's configure callback; test hosts only.
    /// </summary>
    public static IServiceCollection TransformActors(this IServiceCollection services, Func<Actor, Actor> transform)
    {
        ArgumentNullException.ThrowIfNull(transform);
        services.AddSingleton<IAuthoringAuthenticator>(sp => new Transforming(ActivatorUtilities.CreateInstance<DevelopmentTokenAuthenticator>(sp), transform));
        return services;
    }

    private sealed class Transforming(IAuthoringAuthenticator inner, Func<Actor, Actor> transform) : IAuthoringAuthenticator
    {
        public async ValueTask<Actor> AuthenticateAsync(HttpContext context) => transform(await inner.AuthenticateAsync(context).ConfigureAwait(false));
    }
}
