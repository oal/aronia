using Aronia.AspNetCore;
using Aronia.EntityFrameworkCore;
using Aronia.Hosting;
using Aronia.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Shop.Cms;

/// <summary>Aronia and the app's tables in one Postgres database (ConnectionStrings:aronia).</summary>
internal static class Storage
{
    public static AroniaBuilder Content(AroniaBuilder cms, WebApplicationBuilder builder) => cms.UsePostgres(ConnectionString(builder));

    public static DbContextOptionsBuilder App(DbContextOptionsBuilder options, IServiceProvider services, WebApplicationBuilder builder) =>
        options.UseNpgsql(ConnectionString(builder), x => x.UseAronia(services));

    private static string ConnectionString(WebApplicationBuilder builder) =>
        builder.Configuration.GetConnectionString("aronia") ?? throw new InvalidOperationException("Set ConnectionStrings:aronia.");
}
