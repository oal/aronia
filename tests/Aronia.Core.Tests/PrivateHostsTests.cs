using System.Net;
using Aronia.Hosting;
using Aronia.Webhooks;

namespace Aronia.Core.Tests;

/// <summary>Which addresses and host names are the internet's, and which a private network's.</summary>
public sealed class PrivateHostsTests
{
    [Theory]
    [InlineData("93.184.215.14", true)]
    [InlineData("10.1.2.3", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("::ffff:10.1.2.3", false)]
    [InlineData("2606:2800:21f:cb07:6820:80da:af6b:8b2c", true)]
    [InlineData("2a00:1450:4010:c0e::8a", true)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("::10.1.2.3", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("ff02::1", false)]
    // NAT64: by the IPv4 address it stands for; a network's own prefix isn't the internet's.
    [InlineData("64:ff9b::5db8:d70e", true)]
    [InlineData("64:ff9b::a01:203", false)]
    [InlineData("64:ff9b:1::5db8:d70e", false)]
    // Teredo, 6to4, documentation and what nobody has assigned.
    [InlineData("2001::1", false)]
    [InlineData("2001:200::1", true)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2002:a01:203::1", false)]
    [InlineData("3fff::1", false)]
    [InlineData("3fff:1000::1", true)]
    [InlineData("100::1", false)]
    [InlineData("5f00::1", false)]
    public void An_address_is_the_internets_or_not(string address, bool expected) => Assert.Equal(expected, SafeHttp.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("postgres", true)]
    [InlineData("docs.localhost", true)]
    [InlineData("db.INTERNAL", true)]
    [InlineData("cms.default.svc.cluster.local", true)]
    [InlineData("[::1]", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("93.184.215.14", false)]
    [InlineData("db.example.com", false)]
    [InlineData("internal.example.com.", false)]
    public void A_host_name_is_a_private_networks_or_not(string host, bool expected) => Assert.Equal(expected, PrivateHosts.IsPrivate(host));
}
