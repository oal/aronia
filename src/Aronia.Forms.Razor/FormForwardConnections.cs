using Microsoft.Extensions.Options;
using Aronia.Hosting;

namespace Aronia.Forms.Razor;

/// <summary>Tells the host which forwarding connections may be plain HTTP where private targets are allowed.</summary>
internal sealed class FormForwardConnections(IOptions<RazorFormsOptions> options) : IUnencryptedConnections
{
    public IEnumerable<UnencryptedConnection> Find() =>
        UnencryptedConnection.OfUrl($"{RazorFormsOptions.Section}:Forward:Url", options.Value.Forward.Url, siteOnly: true);
}
