using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Hosting;
using Aronia.Razor.Tests.Site;

namespace Aronia.Razor.Tests.Examples;

/// <summary>Where the contact form's messages go: the app's own.</summary>
public sealed class Inbox
{
    public List<(string Email, string Message)> Messages { get; } = [];
}

/// <summary>
/// The app code docs/spec/07-frontend.md shows for visitors who sign in and for forms: its blocks are the regions here
/// (<see cref="DocsExampleTests"/> keeps them the same), in an app that runs.
/// </summary>
public static class ExampleApp
{
    public static void Services(IServiceCollection services)
    {
        #region visitor-services
        // How visitors sign in is the app's own, under a name of its own: the CMS's editors are signed in another way.
        services.AddAuthentication().AddCookie("Visitors", cookie => cookie.LoginPath = "/sign-in");
        #endregion
        services.AddSingleton<Inbox>();
    }

    public static void Cms(AroniaBuilder cms) => cms
        #region visitor-groups
        .AddRazorSite<App>(site =>
        {
            site.VisitorGroups = async context =>
            {
                // Null is a visitor who isn't signed in: they get the public pages, which caches may keep.
                var visitor = await context.AuthenticateAsync("Visitors");
                return visitor.Principal?.FindAll("group").Select(claim => claim.Value).ToList();
            };
            // A members-only page they aren't admitted to: the scheme's Challenge (its sign-in page) or Forbid.
            site.VisitorScheme = "Visitors";
        })
        #endregion
        ;

    public static void Endpoints(WebApplication app)
    {
        // A stand-in for the app's sign-in page.
        app.MapPost("/sign-in", (string group) => Results.SignIn(new ClaimsPrincipal(new ClaimsIdentity([new Claim("group", group)], "Visitors")), authenticationScheme: "Visitors"));

        #region form
        app.UseAntiforgery();
        app.MapMethods("/contact", ["GET", "HEAD"], (bool sent = false) => new SitePageResult<ContactPage>(new { Sent = sent }));
        app.MapPost("/contact", IResult ([FromForm] string email, [FromForm] string message, Inbox inbox) =>
        {
            if (!email.Contains('@', StringComparison.Ordinal))
            {
                return new SitePageResult<ContactPage>(new { Email = email, Message = message, Problem = "Write an email address we can answer." }, StatusCodes.Status422UnprocessableEntity);
            }
            inbox.Messages.Add((email, message));
            return Results.LocalRedirect("/contact?sent=true");
        });
        #endregion
    }
}
