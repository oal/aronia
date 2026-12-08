using Aronia.AspNetCore;
using Aronia.EntityFrameworkCore;
using Aronia.Postgres;
using Microsoft.EntityFrameworkCore;
using Shop.Cms;
using Shop.Model;

// scripts/e2e-efcore.sh's host: the starter's host with the app's own DbContext beside Aronia (docs/spec/10-platform.md,
// "EF Core beside Aronia"), configured as the spec shows, and a pooled read-only context.

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("aronia")
    ?? throw new InvalidOperationException("Set ConnectionStrings:aronia.");

builder.AddAronia(cms => cms
    .UsePostgres(connectionString)
    .AddContentModel<ShopModel>()
    .AddSite<MainSite>()
    .AddSite<OutletSite>());

builder.Services.AddDbContext<ShopDb>((sp, o) => ModelSwitch.Use(o.UseNpgsql(connectionString).UseAronia(sp)));
builder.Services.AddDbContextPool<ReadDb>((sp, o) => o.UseNpgsql(connectionString).UseAronia(sp));

var app = builder.Build();
app.MapAronia();
ShopEndpoints.Map(app);
app.Run();
