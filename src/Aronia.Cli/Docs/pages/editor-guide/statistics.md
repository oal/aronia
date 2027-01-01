# Statistics

How to read views, searches, bot fetches, and findings to act on in the admin.

> **At a glance**
>
> When the optional statistics module is installed, **Statistics** tracks per-site visitor views, searches, missing pages, and bot fetches by kind (AI kinds headlined in To do/Pages, search/other bots in Sources and missing-page detail), turning them into editorial tasks.
>
> - [To do](/docs/editor-guide/statistics#to-do) highlights findings from the last 28 days (such as zero-result searches, 404s, and stale popular pages) with action buttons that, for some findings, start a create-page or create-redirect flow (when the viewer may create entries), while low-click-through and page findings open the results or the page for inspection.
> - Dismissed findings return if their count doubles or after 90 days.
> - [Pages](/docs/editor-guide/statistics#pages) covers every published page across 7, 28, or 90 days (including zero-view pages), and those metrics also appear in the drawer's **Details** tab when you edit an entry, for published page/routed entries and, in unpublish or delete confirmations, only when the entry was viewed or fetched in the last 28 days.
> - Under [what you can see](/docs/editor-guide/statistics#what-you-can-see), every built-in role can view statistics, though roles scoped to part of a site only see the pages their grant covers and do not see site-wide tabs.
> - If counts suddenly drop to zero, check [when something looks wrong](/docs/editor-guide/statistics#when-something-looks-wrong): the front end's service token was likely revoked and needs to be recreated by someone with `tokens.manage`.

**Statistics** (at the bottom of the panel) shows how visitors and bots find and read your site, along with actionable editorial tasks. It appears when the optional statistics module is installed; see [Turn on statistics](/docs/how-to/statistics) to enable it.

All metrics are scoped to a single site. On multi-site hosts, pick the site from the site switcher.

## To do

**Statistics** opens on **To do**, listing up to 20 actionable findings (at most 8 of any one kind) from the last 28 days, ranked by impact across all kinds.

> **Screenshot of the admin**
>
> 1. **Tabs:** To do, Pages, Searches, Missing pages, and Sources.
> 2. **Finding:** frequency, affected content, and why it matters.
> 3. **Action button:** starts the fix directly, such as creating a page titled with the search term.
> 4. **Dismiss:** hides the finding for everyone on the site.
> 5. **Site summary:** separate charts for human views and AI bot fetches, plus top pages.

| Finding | What it means | Suggested action |
| --- | --- | --- |
| "…" finds nothing | Visitors searched this term at least 3 times by default, and the latest search returned 0 results. | **Create page** covering the topic, or add the term to an existing page. |
| "…" finds pages, but few open them | At least 10 searches by default, with a click-through rate of 10% or less. Results may not look relevant. | **See results**, then review titles and summaries of matching pages. |
| An address doesn't exist | Visitors hit this 404 URL at least 3 times, often from a broken link or moved page. | **Create redirect** (Aronia suggests the closest existing page when available). |
| AI search hasn't fetched a page since it changed | AI bots fetched the page at least 5 times in the last 28 days, and an AI search crawler fetched it before a publish over a week ago without returning since. | Usually no action needed. **Open page** to verify the published content. |
| AI bots ask for an address that doesn't exist | AI bots hit this 404 URL at least 3 times, while human hits are below 3 (URLs with 3+ human hits appear under missing pages instead). | **Create redirect** so crawlers reach the right URL. |
| A popular page, not updated in a year | Viewed at least 50 times in the period and last published over a year ago. | **Open page** to verify the content is still accurate. |

Publishing a redirect clears its missing-URL finding. A `410` redirect also clears the finding because the URL is intentionally retired. View all site redirects under [Redirects](/docs/editor-guide/content#redirects) in the **Site** tab.

Dismissed findings stay hidden for 90 days, or reappear earlier if their count doubles. Click **Undo** to restore one immediately.

**Today** also surfaces up to four findings: the top four for the active site, or a round-robin mix across sites under **All sites**.

## Pages

**Pages** lists every published page with its view count, trend, and AI fetch count, including pages with zero views.

> **Screenshot of the admin**
>
> 1. **Period:** last 7, 28, or 90 days (configured in the panel alongside filters).
> 2. **Filters:** rising views (up >10% with 20+ views in either period), falling views (down >5%, same threshold), pages never fetched by AI search (published >7 days ago) or not re-fetched since last publish, **Fewer views, steady AI fetches** (views down ≥20% while AI fetches drop ≤5%, with 20+ prior views and fetches; 7- and 28-day periods only), and pages older than a year.
> 3. **Page list:** sort by views or fetches, then select a page to inspect its details.
> 4. **Page details:** daily views with publish markers, AI-search bots active on the site over the last 28 days (showing last fetch time relative to the last publish, or never fetched), other AI bots, and search terms leading to the page.

Trends compare the selected period's daily average against the preceding period, excluding today. Pages show **New** when there is no prior traffic or views rose over 500%, and **Too early to compare** when tracking started mid-period.

The same page metrics appear in the editor drawer's **Details** tab for published pages and routed entries. Unpublish and delete confirmation dialogs also display the page's 28-day views and AI fetches.

## Searches, missing pages, and sources

- **Searches:** lists visitor search terms, latest result counts, and click-through rates. Expand a row to see which pages visitors opened. Terms with fewer than 3 searches are hidden, unless your site uses another limit.
- **Missing pages:** lists 404 URLs requested by visitors or bots.
- **Sources:** shows referring domains for visitors and crawler categories for bots (classified by user-agent).

## What you can see

All built-in roles can view statistics. If your grants cover only part of the site, **To do** and **Pages** show only pages you can read, and site-wide tabs and findings (searches, missing pages, and sources) are hidden.

## When something looks wrong

- **Nothing is counted yet:** the front end has not sent any events yet.
- **Nothing is counted here:** statistics collection is disabled on this host (for example, in development).
- **This is a copy, and nothing is counted here:** the database was restored from another environment. Non-production hosts pause collection and drop buffered batches until the database is adopted; production hosts keep counting. Adopting resumes counting from that point forward. See [How statistics are counted](/docs/topics/statistics).
- **Numbers suddenly drop to zero:** the front end's [service token](/docs/how-to/statistics#2-give-the-front-end-a-token) was likely revoked (for example, because its creator signed out or was disabled). An administrator must issue a new token.

Aronia's totals will differ from client-side analytics tools. See [How statistics are counted](/docs/topics/statistics) for what is measured and stored.

Source: https://getaronia.com/docs/editor-guide/statistics
