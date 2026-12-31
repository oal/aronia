using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Aronia.Razor;

namespace Aronia.Forms.Razor;

/// <summary>The site's form addresses: <c>POST /__aronia/form</c> and the script at <c>/__aronia/forms.js</c>.</summary>
internal sealed class FormRoutes : ISiteRoute
{
    public const string SubmitPath = "/__aronia/form";

    public void Map(IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.Map(SubmitPath, (RequestDelegate)FormEndpoint.SubmitAsync);
        endpoints.MapMethods(EmbeddedFormsScript.Path, [HttpMethods.Get, HttpMethods.Head], (RequestDelegate)EmbeddedFormsScript.File.WriteAsync);
    }
}
