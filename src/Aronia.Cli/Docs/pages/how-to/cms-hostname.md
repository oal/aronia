# Give the CMS its own host name

Serve the admin UI, APIs, and sign-in on a separate hostname from your public site, and configure site security headers.

> **At a glance**
>
> Isolating the CMS on its own hostname keeps scripts on public pages out of the admin's browser origin. If you keep both on one hostname, avoid third-party scripts on public pages and send a strict Content Security Policy.
>
> - Set `Aronia:Admin:Origin` and `Aronia:Identity:Issuer` to the CMS hostname, and set `Aronia:Sites:{site}:Origin` to the public site hostname. Any reverse proxy must forward the `Host` header.
> - With separate hostnames, `/admin`, APIs, sign-in, `/mcp`, and `/.well-known` answer on the CMS hostname, site pages answer on the site hostname, and `/health` answers on any hostname ([Give the CMS its own hostname](/docs/how-to/cms-hostname#give-the-cms-its-own-hostname)).
> - Review the security headers sent by `Aronia.Razor`, Astro, and TanStack Start, how `frameAncestors` and `contentSecurity` adjust them, and what they do not cover ([The site's own headers](/docs/how-to/cms-hostname#the-site-s-own-headers)).
> - Verify with `dotnet aronia doctor`. A shared hostname is reported as a `sharedHostName` note rather than a warning.

Serve the admin, the APIs, and sign-in from a separate CMS hostname, and set the security headers that site pages send. Use this setup when `Aronia.Razor` renders the site and the CMS from one process, or when a proxy sends `/admin` and the APIs to the host and everything else to a front end.

You can use one hostname for both, including in production, which is simpler to run. Separating them keeps public page scripts out of the admin's browser origin. [Configuration](/docs/ref/configuration) lists every key.

## Give the CMS its own hostname

> **Warning: A shared hostname lets page scripts act as the editor**
>
> When the site and admin share a hostname, the browser treats them as one origin. Any script running on a public page, such as a third-party tag or an injection bug in a template, runs with the session of any editor who visits the page and can call the Authoring API within their permissions. `HttpOnly` cookies and the admin's Content Security Policy do not stop same-origin requests.

[Step-up verification](/docs/topics/security#approvals-and-passkey-step-up) still applies on a shared hostname. Privileged actions require verification within the last 10 minutes, controlled by `Aronia:Approvals:StepUpWindow`.

Give the CMS its own hostname alongside the site's origin:

```json
{
  "Aronia": {
    "Sites": { "main": { "Origin": "https://www.example.com" } },
    "Admin": { "Origin": "https://cms.example.com" },
    "Identity": { "Issuer": "https://cms.example.com" }
  }
}
```

`Aronia:Admin:Origin` is where people open the CMS. When it is not set, the host uses the issuer's origin. Set `Aronia:Identity:Issuer` to the same hostname, because sign-in, its links, and OAuth metadata live at the issuer's hostname. With separate hostnames, each hostname serves only its own routes. If `Identity:Issuer` is a different host from `Admin:Origin`, the issuer host also serves the CMS routes. When both use the same CMS hostname:

- The admin, Authoring and Query APIs, sign-in, MCP, and `/.well-known` are served on the CMS hostname, and on the issuer hostname when it is a different host. Their cookies belong to those hostnames alone.
- The site's pages are served on the site hostname, so scripts on public pages cannot run on the admin's origin. `/admin` and `/api` on the site hostname remain free for your pages.
- Any other hostname, such as the IP address a load balancer probes, gets the site's pages and `/health`. If not every rendered site has an origin distinct from the CMS, other hostnames also get the CMS routes.
- Your app's own endpoints and static files respond on every hostname. An endpoint that renders a site page, such as a search page, returns `404` on the CMS hostname.

Two hostnames under one domain (`www.example.com` and `cms.example.com`) are enough because browsers treat them as two origins. The host reads the [`Host` header](/docs/how-to/deploy#3-trust-your-reverse-proxy), so a proxy in front must pass it on.

`dotnet aronia doctor` reports a site that shares the CMS hostname as a note (`sharedHostName`), not a warning. Outside development, the host logs a warning at startup for each site it renders at the CMS address. If you keep a single hostname, avoid loading third-party scripts on site pages and send a strict Content Security Policy.

## The site's own headers

`Aronia.Razor` and the Astro and TanStack Start adapters send these headers with the site's pages, unless your app sets them itself:

- `X-Content-Type-Options: nosniff`
- `Referrer-Policy: strict-origin-when-cross-origin`
- `Content-Security-Policy: frame-ancestors 'self'`, so no other site can show your pages in a frame. In the admin's preview, the admin's origin is added automatically.

To let another site frame your pages, list it in `frameAncestors` (`FrameAncestors` in Razor).

With `contentSecurity` (`ContentSecurity` in Razor), pages get a full policy. The starters enable it by default, and an existing site gets it when you add the option. It allows the site's own files, inline styles, and images and media over `https`. It blocks other sites' scripts, styles, fonts, frames, and form targets until you [list them](/docs/how-to/deploy#allow-scripts-from-other-sites). Inline scripts are blocked too, except the ones the framework writes, which are allowed by hash.

If your app sets a `Content-Security-Policy` on a response, that policy replaces the one from `contentSecurity`. It only gets `frame-ancestors` added when it has none.

Pages in Astro with `contentSecurity` enabled are an exception, because Astro writes its own policy over one set with `Astro.response.headers`. To forbid framing for one page, add this to the page's frontmatter:

```ts
Astro.csp?.insertDirective("frame-ancestors 'none'");
```

The rest of the policy stays, and `frameAncestors` is not added. This has no effect under Astro's development server, which sends no policy. To send a whole policy of your own, set it on an endpoint's `Response`, or in a middleware that runs after `aroniaMiddleware` in a `sequence`.

A page nobody may frame cannot be shown in the admin's preview either.

The headers do not cover:

- Files the front end's static server sends itself, such as stylesheets and `public/`.
- Pages Astro prerenders. Their policy is a `<meta>` element, which cannot say who may frame them. Add the headers in the web server in front.
- `Strict-Transport-Security`, which belongs to your proxy.

If your images are served over plain `http` from another address, list that address in `images`.

## Check it worked

1. Open the admin at the CMS hostname and a page at the site hostname. The site hostname keeps `/admin` and `/api` free for your pages.
2. Run `dotnet aronia doctor` and check that a shared hostname shows as the note `sharedHostName`, or that no shared-host warning is logged at startup.
3. Load a page from the site hostname and check the response headers for `X-Content-Type-Options`, `Referrer-Policy`, and `Content-Security-Policy`, or the stricter policy from `contentSecurity`.

Source: https://getaronia.com/docs/how-to/cms-hostname
