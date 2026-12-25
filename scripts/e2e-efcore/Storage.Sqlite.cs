using Aronia.AspNetCore;
using Aronia.EntityFrameworkCore;
using Aronia.Hosting;
using Aronia.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Shop.Cms;

/// <summary>Aronia in data/aronia.db, as the starter has it, and the app's tables in a file of their own beside it.</summary>
internal static class Storage
{
    public static AroniaBuilder Content(AroniaBuilder cms, WebApplicationBuilder builder) => cms.UseSqlite(Path.Combine(Data(builder), "aronia.db"));

    public static DbContextOptionsBuilder App(DbContextOptionsBuilder options, IServiceProvider services, WebApplicationBuilder builder) =>
        options.UseSqlite($"Data Source={Path.Combine(Data(builder), "shop.db")}", x => x.UseAronia(services));

    private static string Data(WebApplicationBuilder builder)
    {
        var data = Path.Combine(builder.Environment.ContentRootPath, "data");
        // The app's own file needs its folder before Aronia's host has made it (dotnet ef).
        Directory.CreateDirectory(data);
        return data;
    }
}
