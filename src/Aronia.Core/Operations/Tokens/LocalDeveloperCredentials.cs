using System.Text.Json.Nodes;
using Aronia.Storage;

namespace Aronia.Operations.Tokens;

/// <summary>
/// The local developer is an identity of development only (docs/spec/09-security.md#identity): nothing made by it or
/// acting as it works outside development. A credential is the local developer's when it belongs to it (a personal,
/// agent, OAuth or preview token of the user <c>local-developer</c>), when it made it (a service or read token, a service
/// client), or when it was made through one of those (stamped <c>localDeveloper</c> in the token's details or the
/// client's metadata), so a development database restored on another host grants nothing through any of them.
/// </summary>
public static class LocalDeveloperCredentials
{
    /// <summary>The key a token's details (or a client's metadata) carries when the local developer's credentials made it.</summary>
    public const string Key = "localDeveloper";

    /// <summary>Whether the local developer may act on a host of this environment kind: development only.</summary>
    public static bool AllowedOn(HostInfo? host) => (host?.Environment ?? "production") == "development";

    /// <summary>Whether a token is the local developer's: its, made by it, or made through one of its credentials.</summary>
    public static bool Made(TokenRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        return row.UserId == Actor.LocalDeveloperId || row.CreatedBy.Id == Actor.LocalDeveloperId || Stamped(row.Details);
    }

    /// <summary>Whether a service client is the local developer's: registered by it, or through one of its credentials.</summary>
    public static bool Made(ClientRow client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.CreatedBy?.Id == Actor.LocalDeveloperId || Stamped(client.Metadata);
    }

    /// <summary>Whether the actor of an operation is the local developer or acts through one of its credentials (its token read again).</summary>
    public static async ValueTask<bool> ActsAsAsync(OperationContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (ctx.Actor.Id == Actor.LocalDeveloperId)
        {
            return true;
        }
        return ctx.Actor.TokenId is { } tokenId && await ctx.Session.Operations.GetTokenAsync(tokenId, ct).ConfigureAwait(false) is { } token && Made(token);
    }

    /// <summary>Stamps details (or metadata) as made through the local developer's credentials.</summary>
    public static void Stamp(JsonObject details)
    {
        ArgumentNullException.ThrowIfNull(details);
        details[Key] = true;
    }

    private static bool Stamped(JsonObject? values) => values?[Key] is JsonValue value && value.TryGetValue<bool>(out var stamped) && stamped;
}
