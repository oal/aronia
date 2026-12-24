using Aronia.EntityFrameworkCore;
using Aronia.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Aronia.IntegrationTests;

/// <summary>
/// Every test DbContext's options: a test process makes a host per test and so a service provider per schema registry,
/// which is more than EF's advisory limit of twenty for one process. The warning is about an app's options, not about
/// these separate hosts.
/// </summary>
internal static class EntityFrameworkTestOptions
{
    public static DbContextOptions<T> For<T>(AroniaTestHost host) where T : DbContext
    {
        var builder = new DbContextOptionsBuilder<T>();
        builder.UseNpgsql(host.ConnectionString).UseAronia(host.Services)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        return builder.Options;
    }
}
