# Sign-in, OAuth and the host's own pages

- OAuth (`Aronia.Identity`) is our own server over the token store (ADR 0023, kept for v1): access tokens are `api_tokens` of
  kind `oauth`, bound to a resource by `details.audience`; the MCP server accepts only those issued for it.
- M8-B1's OAuth additions live beside the code flow: `AuthorizationServer.Flows.cs` (registration, the device flow,
  client credentials), `ClientMetadataResolver` (resolves `dcr_` ids from `clients` as it does CIMD URLs; the
  redirect-host allow-list), and `ConnectionOperations.cs` in the core (`connections.*`, `clients.*`). A device
  sign-in is an authorization request without a redirect URI that names its device grant, so it reuses the sign-in and
  consent pages. Remembered consent is a live connection that covers the request (https redirects only). A user's
  writes take the user's access lock shared in the executor (`LockUserAccessAsync`) before anything else; keep new
  identity writes that create tokens for a user behind it (or the user row's `FOR KEY SHARE`, as the authorization
  server does). A provider's trusted email finds a user who already signs in another way only with `LinkByEmail`
  (`IdentityFixTests`, `OAuthServerTests`).
- The host's own pages and emails (`Aronia.Identity`, `UserAccounts`) take every word from `HostText.resx` and
  `HostText.{language}.resx` (`src/Aronia.Core/Localization`): a page through `PageText` (`t["Key"]`, `t.Html` encodes the
  template and takes encoded arguments), a problem a page shows as a `HostMessage` (key and arguments; its English is
  what logs and the API see), an email in the recipient's `users.language`. Add a key to every file with the same
  placeholders (`HostTextTests` fails otherwise, and on a key the code names that doesn't exist); developer-facing
  protocol errors (token, register, revoke, client metadata) stay English. Each language's wording follows `packages/admin/src/i18n/{language}.ts`.
- The pages are styled only by `Assets/pages.css`, a copy of the admin's tokens: keep it in step with `packages/admin/src/styles.css` (`test/tokens.test.ts` checks both, in `pnpm test`).
