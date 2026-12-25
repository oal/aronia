using Aronia.AspNetCore;
using Aronia.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Shop.Cms;
using Shop.Model;

// scripts/e2e-efcore.sh's host: the starter's host with the app's own DbContext beside Aronia (docs/spec/10-platform.md,
// "EF Core beside Aronia"), configured as the spec shows, and a pooled read-only context. What differs between the storages
// is in Storage.cs, which the script copies from Storage.Postgres.cs or Storage.Sqlite.cs.

var builder = WebApplication.CreateBuilder(args);

builder.AddAronia(cms => Storage.Content(cms, builder)
    .AddContentModel<ShopModel>()
    .AddSite<MainSite>()
    .AddSite<OutletSite>());

builder.Services.AddDbContext<ShopDb>((sp, o) => ModelSwitch.Use(Storage.App(o, sp, builder)));
builder.Services.AddDbContextPool<ReadDb>((sp, o) => Storage.App(o, sp, builder));

var app = builder.Build();
app.MapAronia();
ShopEndpoints.Map(app);
app.Run();
