using Example.Model;
using Aronia.Reading;

namespace Example.Razor;

public static class SearchEngines
{
    /// <summary>The articles an editor hid from search engines ("Hide from search engines"), which the sitemap leaves out.</summary>
    public static async Task<IReadOnlyCollection<Guid>> HiddenAsync(SiteReader site, CancellationToken cancellationToken)
    {
        var hidden = new List<Guid>();
        // The journal is the main site's: the help centre has no articles to hide.
        if (site.Scope.Site.Id != "main")
        {
            return hidden;
        }
        string? next = null;
        do
        {
            var articles = await site.Query<Article>().Take(500).After(next).ToPageAsync(cancellationToken);
            hidden.AddRange(articles.Items.Where(a => a.Entry.Seo.NoIndex).Select(a => a.Id));
            next = articles.Next;
        }
        while (next is not null);
        return hidden;
    }
}
