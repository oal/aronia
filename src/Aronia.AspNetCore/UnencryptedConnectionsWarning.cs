using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.Hosting;

namespace Aronia.AspNetCore;

/// <summary>
/// At startup outside development, one warning that names the settings whose connections go unencrypted to somewhere that isn't
/// clearly a private network (docs/spec/09-security.md#unencrypted-connections). Warn, never refuse: a tunnel or a private network
/// behind a public-looking name is legitimate, and the host can't tell.
/// </summary>
public sealed partial class UnencryptedConnectionsWarning(IOptions<AroniaHostOptions> options, IEnumerable<IUnencryptedConnections> connections,
    ILogger<UnencryptedConnectionsWarning> logger) : Aronia.Webhooks.IAroniaStartupTask
{
    public Task RunAsync(CancellationToken cancellationToken)
    {
        if (options.Value.EnvironmentKind == EnvironmentKind.Development)
        {
            return Task.CompletedTask;
        }
        var found = connections.SelectMany(c => c.Find()).Where(c => (c.SiteOnly || !options.Value.SiteOnly) && !PrivateHosts.IsPrivate(c.Host))
            .Select(c => $"{c.Setting} ({c.Host})").Distinct(StringComparer.Ordinal).ToList();
        if (found.Count > 0)
        {
            LogUnencrypted(logger, string.Join(", ", found));
        }
        return Task.CompletedTask;
    }

    public Task RunSiteOnlyAsync(CancellationToken cancellationToken) => RunAsync(cancellationToken);

    [LoggerMessage(Level = LogLevel.Warning, Message = "These connections may go unencrypted outside this host's private network: {Connections}. What they carry (content, passwords, tokens) can be read and changed on the way. Use https, or TLS for a database (SSL Mode=VerifyFull) and SMTP. If the connection is private all the same, through a tunnel or a private network, nothing needs to change.")]
    private static partial void LogUnencrypted(ILogger logger, string connections);
}
