using System.Globalization;
using Aronia.AspNetCore;
using Aronia.PackageModel;
using Aronia.Reading;
using Aronia.Sqlite;
using Aronia.TestPackage;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);
builder.AddAronia(cms =>
{
    var database = builder.Configuration.GetConnectionString("aronia") ?? throw new InvalidOperationException("Set ConnectionStrings:aronia.");
    const string sqlite = "Data Source=";
    if (!database.StartsWith(sqlite, StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidOperationException("The package host runs on a SQLite file.");
    }
    cms.UseSqlite(database[sqlite.Length..])
        .AddContentModel<PackageSiteModel>()
        .AddSite<MainSite>()
        .AddValidator<SurveyForm, SurveyFormCheck>();
});
var app = builder.Build();
app.MapAronia();
// A typed read in process, so the native binary also proves the generated readers and component serializers of package types.
app.MapGet("/typed/{id:guid}", (RequestDelegate)(async context =>
{
    var id = Guid.Parse((string)context.Request.RouteValues["id"]!);
    var readers = context.RequestServices.GetRequiredService<SiteReaders>();
    var reader = await readers.OpenAsync(new ReadRequest { Site = "main" }, cancellationToken: context.RequestAborted);
    var read = await reader.EntryAsync<SurveyForm>(id, cancellationToken: context.RequestAborted);
    if (read is null)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    var form = read.Entry;
    var inputs = form.Inputs.Select(component => component.Value switch
    {
        SurveyText text => $"text:{text.Prompt}:{text.Required}",
        SurveyNote note => $"note:{note.Text}",
        _ => "?",
    });
    var line = string.Join("|",
        form.Name,
        form.Anonymous.ToString(CultureInfo.InvariantCulture),
        form.Rounds.ToString(CultureInfo.InvariantCulture),
        form.Hint,
        form.Tone.ToString(),
        string.Join(",", form.Tags),
        form.Meta.Source ?? "",
        string.Join(",", inputs));
    await context.Response.WriteAsync(line, context.RequestAborted);
}));
app.Run();
