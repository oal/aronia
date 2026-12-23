# The kitchen-sink demo

The sample site (`samples/`) as a public demo, run with Docker Compose behind [Dokploy](https://dokploy.com)'s Traefik.
Projects made with `dotnet new aronia` don't use any of this.

It runs as a **test environment** (`Aronia:Environment=test`): `aronia reset` works, search engines are told to stay
away, and everything else is as in production.

## Deploy

1. Point the domains' DNS at the server: `DOMAIN` (the main site, the admin and the APIs) and, when you serve it,
   `DOCS_DOMAIN` (the second site, the help centre). The site and its sign-in are https only, and the
   compose file's routers listen on Traefik's HTTP entrypoint (`web`), so **TLS must end in front of Traefik**: a proxy (Caddy, say) or a CDN
   that sends both domains on to Traefik's HTTP port over a private network, sets `X-Forwarded-Proto` and is trusted by Traefik to
   (`forwardedHeaders.trustedIPs` on `web`). Where Traefik ends TLS itself, change both routers' `entrypoints` to `websecure` and add
   `tls.certresolver` with your resolver's name.
2. In Dokploy, create a Compose service from this repository with the compose path
   `./deploy/kitchensink/docker-compose.yml`. Leave its Domains tab empty: the compose file's labels do the routing.
3. Set the variables listed at the top of [docker-compose.yml](docker-compose.yml) in the Environment tab, and deploy.

`PROXY_NETWORK` must hold the subnet Traefik reaches the host from, or the host counts every visitor as one client in its
rate limits. `docker network inspect dokploy-network --format '{{(index .IPAM.Config 0).Subnet}}'` prints it.

## First sign-in and content

On the server, print a link that registers the administrator's passkey (it works once, for 24 hours):

```sh
docker exec <cms container> dotnet Example.Cms.dll recovery-link <ADMIN_EMAIL>
```

Open it, then sign the CLI in and seed the site, from `samples/` in a checkout of the deployed commit. Do it in this
order: using a recovery link revokes the person's earlier tokens.

```sh
alias aronia='dotnet run --project ../src/Aronia.Cli --'
aronia login --admin --env https://kitchensink.example.com
aronia seed --env https://kitchensink.example.com
aronia graphql register web/src/aronia.documents.json --env https://kitchensink.example.com
```

The seed fills both sites. The help centre is served by the same front end at `https://<DOCS_DOMAIN>`, which picks the
site by host name; the admin previews its pages there (a preview link made for the docs site opens on that origin).

`DOCS_DOMAIN` is optional. Without it the deploy works as before it existed: the docs site has no origin (an empty
`Aronia__Sites__docs__Origin` is none), so its content is seeded and can be edited in the admin, but nothing serves it,
the admin's editor says it has no preview, and `aronia doctor` warns that it has no origin. Set it once its DNS points
here, and redeploy.

`graphql register` stores the front end's GraphQL documents, without which article pages have no author card. Run it
again after a deploy that changed them. Invite testers from People in the admin, which gives a link to pass on.

## Reset

```sh
aronia reset --env https://kitchensink.example.com
```

It deletes all content and applies the seed again. Users, passkeys and registered documents stay. Redeploying alone
keeps the content, which lives in the `pgdata` and `blobs` volumes.
