using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.Storage;

namespace Aronia.AspNetCore;

/// <summary>
/// The ASP.NET Core Data Protection key ring in the Aronia system schema (<c>data_protection_keys</c>), so every replica
/// and every restart protects and unprotects with the same keys: the OIDC sign-in's correlation and nonce cookies, the
/// external sign-in cookie and anything else the host protects stay valid (docs/spec/09-security.md). The repository
/// interface is synchronous; Data Protection reads the ring rarely (it caches it for hours) and writes it once per key.
/// </summary>
public sealed class AroniaXmlRepository(IStorage storage, TimeProvider clock) : IXmlRepository
{
    public IReadOnlyCollection<XElement> GetAllElements() => Task.Run(async () =>
    {
        await using var session = await storage.BeginAsync(CancellationToken.None).ConfigureAwait(false);
        var keys = await session.Platform.GetDataProtectionKeysAsync(CancellationToken.None).ConfigureAwait(false);
        await session.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return (IReadOnlyCollection<XElement>)[.. keys.Select(xml => XElement.Parse(xml))];
    }).GetAwaiter().GetResult();

    public void StoreElement(XElement element, string friendlyName)
    {
        ArgumentNullException.ThrowIfNull(element);
        var name = string.IsNullOrEmpty(friendlyName) ? "key-" + Guid.NewGuid().ToString("N") : friendlyName;
        Task.Run(async () =>
        {
            await using var session = await storage.BeginAsync(CancellationToken.None).ConfigureAwait(false);
            await session.Platform.InsertDataProtectionKeyAsync(name, element.ToString(SaveOptions.DisableFormatting), clock.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
            await session.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        }).GetAwaiter().GetResult();
    }
}

/// <summary>
/// Points Data Protection at <see cref="AroniaXmlRepository"/> unless the host chose a repository itself
/// (<c>PersistKeysToFileSystem</c>, a blob store): a post-configure, so it sees the host's own configuration. A site-only
/// host writes nothing, so it never makes a key there: it protects (its forms' tokens, say) with the ones the host with the
/// CMS makes.
/// </summary>
internal sealed class AroniaKeyRingSetup(IStorage storage, TimeProvider clock, IOptions<AroniaHostOptions> host) : IPostConfigureOptions<KeyManagementOptions>
{
    public void PostConfigure(string? name, KeyManagementOptions options)
    {
        if (options.XmlRepository is null)
        {
            options.XmlRepository = new AroniaXmlRepository(storage, clock);
            options.AutoGenerateKeys &= !host.Value.SiteOnly;
        }
    }
}

/// <summary>
/// Warms the key ring once at startup, after the system migrations: under an advisory lock, a host whose ring (in
/// <c>data_protection_keys</c>) has no key that is active now creates one. Without it, replicas that start together
/// against an empty ring each create a key on their first protect, and for a while each protects with a key the others
/// don't have yet. Only for the Aronia repository; a host that chose its own repository manages its own keys. A site-only host
/// makes none, and says so when there is none.
/// </summary>
internal sealed partial class DataProtectionWarmup(IStorage storage, IOptions<KeyManagementOptions> options, IKeyManager keys, ILogger<DataProtectionWarmup> logger)
    : Aronia.Webhooks.IAroniaStartupTask
{
    public Task RunSiteOnlyAsync(CancellationToken cancellationToken)
    {
        if (options.Value.XmlRepository is AroniaXmlRepository && !keys.GetAllKeys().Any(k => !k.IsRevoked))
        {
            LogNoKeys(logger);
        }
        return Task.CompletedTask;
    }

    [LoggerMessage(LogLevel.Error, "The database has no Data Protection keys (data_protection_keys), and a site-only host makes none: pages with a form and visitors' sign-in fail here until the host with the CMS has made one, which it does when it starts. If that host keeps its keys elsewhere (PersistKeysTo…), configure this one the same way.")]
    private static partial void LogNoKeys(ILogger logger);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (settings.XmlRepository is not AroniaXmlRepository || !settings.AutoGenerateKeys)
        {
            return;
        }
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        await session.Platform.AcquireDataProtectionLockAsync(cancellationToken).ConfigureAwait(false);
        // Data Protection decides which key is active by the system clock (not the host's TimeProvider), so the warm-up does too.
        var now = TimeProvider.System.GetUtcNow();
        // The key manager reads the ring from the repository (its own sessions see every committed key): a replica that
        // waited for the lock finds the key the first one made.
        if (!keys.GetAllKeys().Any(k => !k.IsRevoked && k.ActivationDate <= now && k.ExpirationDate > now + TimeSpan.FromDays(2)))
        {
            keys.CreateNewKey(now, now + settings.NewKeyLifetime);
        }
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
