# People are counted in the browser, bots on the server, and only totals are kept

The statistics module ([10](../spec/10-platform.md#statistics)) counts how people and AI find and read a site.
Something has to see each reading, and something has to remember it. A page can be read without the CMS hearing of it: front ends keep pages in their
own cache, browsers move between pages without loading one, and crawlers run no JavaScript.

## Considered options

1. **Count Query API reads in the CMS.** Nothing to install in the site. But a cached page makes no read, one page makes several, a build or a
   preload makes many, and the reads say nothing about who the page was for.
2. **Count requests in the site's server.** Sees cached pages and crawlers. But it doesn't see navigation in the browser, counts prefetches and
   scanners as people, and telling people from machines by user agent fails for every machine that doesn't say what it is.
3. **Count everything with a script in the browser.** What analytics tools do, and right for people. Crawlers don't run it, so AI's fetches are missing.
4. **The browser for people, the site's server for bots.**

And for what is remembered: every event with a session id, which any question can be asked of later; or a number per day and entry, which answers only the
questions it was made for. Fetches per page are kept per day too, for 90 days: a month can't answer "the last 28 days".

## Decision

**People are counted by their browser, bots by the site's server in front of its page cache, and the two are never added together.** The browser posts to
the site's own origin, and the site's server passes the counts on to the CMS in batches, with a token that can do nothing else. **Only totals are
stored**: per day and entry, term, address, referrer host or bot. No events, no identifiers, nothing about a person.

Bots are what they say they are ("identifies as"). Their names are stored and what they are for is looked up when reading, so a corrected list corrects
old numbers.

## Consequences

- There is nothing to leak or delete about a visitor, and no cookie. In return there are no unique visitors, sessions or paths through the site, and a
  question nobody thought of can't be asked of old data.
- A page a CDN answers from its cache reaches neither the site nor the CMS: people are counted, bots aren't. The admin says so.
- A fully static site has no server to pass counts on, and isn't supported. Opening the CMS to posts from any browser was the alternative.
- Three front ends each need the browser's part, the server's part and the entry's id kept with a cached page. What they send is judged in one place,
  the CMS: which bot it was, whether the entry is published, what may be stored.
- Counting never holds a page up, so counts are lost when the CMS is down or a process dies. The numbers show direction, not accounts.
- Anybody can post a view or send a bot's user agent. Nothing but the numbers depends on them: caps bound what is stored, and no access is decided by them.
