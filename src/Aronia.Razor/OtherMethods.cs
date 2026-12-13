using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Template;
using Aronia.AspNetCore;

namespace Aronia.Razor;

/// <summary>
/// Which methods the app's other endpoints take at a path. The site's pages answer every path, so ASP.NET Core no longer says
/// 405 for an endpoint that takes another method (a form's <c>POST</c>, a <c>GET</c> asked with <c>HEAD</c>). It is asked only where
/// the site has no page, so a page and the endpoint its form posts to may share an address.
/// </summary>
internal sealed class OtherMethods(EndpointDataSource endpoints, ParameterPolicyFactory policies, HostNames names)
{
    private sealed record Route(Endpoint Endpoint, TemplateMatcher Matcher, IReadOnlyList<(string Parameter, IRouteConstraint Constraint)> Constraints, IReadOnlyList<string> Methods);

    private sealed record Table(IReadOnlyList<Endpoint> From, IReadOnlyList<Route> Routes);

    // One object, so a request never sees one table's endpoints with another's routes.
    private volatile Table? _table;

    /// <summary>The methods an endpoint at the request's path takes when the request's isn't one, as <c>Allow</c> lists them; null when there is none.</summary>
    public string? Allowed(HttpContext context)
    {
        var all = endpoints.Endpoints;
        var table = _table;
        if (table is null || !ReferenceEquals(table.From, all))
        {
            _table = table = new Table(all, Read(all));
        }
        var here = names.On(context);
        var methods = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var route in table.Routes)
        {
            var values = new RouteValueDictionary();
            if (here.Answers(route.Endpoint) && route.Matcher.TryMatch(context.Request.Path, values) &&
                route.Constraints.All(c => c.Constraint.Match(context, null, c.Parameter, values, RouteDirection.IncomingRequest)))
            {
                methods.UnionWith(route.Methods);
            }
        }
        return methods.Count == 0 || methods.Contains(context.Request.Method) ? null : string.Join(", ", methods);
    }

    private List<Route> Read(IReadOnlyList<Endpoint> all)
    {
        var routes = new List<Route>();
        foreach (var endpoint in all.OfType<RouteEndpoint>())
        {
            if (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is not { Count: > 0 } methods || methods.Contains(HttpMethods.Get) && methods.Contains(HttpMethods.Head))
            {
                // One that takes every method, or both of a page's, was asked before the page.
                continue;
            }
            routes.Add(new Route(endpoint, new TemplateMatcher(new RouteTemplate(endpoint.RoutePattern), new RouteValueDictionary(endpoint.RoutePattern.Defaults)),
                [.. from policy in endpoint.RoutePattern.ParameterPolicies
                    from reference in policy.Value
                    let constraint = policies.Create(endpoint.RoutePattern.GetParameter(policy.Key), reference) as IRouteConstraint
                    where constraint is not null
                    select (policy.Key, constraint)],
                [.. methods]));
        }
        return routes;
    }
}
