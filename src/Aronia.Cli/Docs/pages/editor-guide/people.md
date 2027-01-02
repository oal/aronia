# People

Inviting teammates, roles, connected apps, recovery links, and disabling or removing accounts.

**People** lists every user who can sign in to the CMS, along with their roles and sign-in method. It appears at the bottom of the panel for users with `users.manage` or `tokens.manage`; see [Permissions](/docs/ref/permissions#permissions) for what each permission allows.

> **Screenshot of the admin**
>
> 1. **Invite…:** invite a user by email or generate a shareable link.
> 2. **Roles:** lists each person's roles and notes when a role comes from configuration or an identity provider.
> 3. **A person's name:** opens their profile page to edit roles or access.

Use the panel to search by name, email, or ID and filter by account state.

## Invite someone

1. Click **Invite…** in the bar and enter the person's email address.
2. Choose how to deliver the invitation. An email invitation stays valid for [seven days by default](/docs/ref/configuration#identity-and-oauth-aronia-identity). **Get a link to share** displays a single-use link once (valid for 24 hours by default) without sending email.
3. Choose the email language and initial roles (assigning roles requires `roles.manage`, listed in [Permissions](/docs/ref/permissions#permissions)).

> **Warning: Whoever opens a shared link signs in as that person**
>
> Share invitation links only over a trusted channel.

An invitation expires as soon as the person signs in.

## A person's page

A user's page displays their sign-in method, roles, and access. Available actions depend on their account state:

- **Edit roles…** updates CMS-assigned roles. Roles defined in configuration or an identity provider can only be changed there. A **limited grant** scopes a role to a site, a page subtree, specific types, specific languages, or only the user's own entries. In the admin, you can pick a subtree page from the first three levels of the site's tree. To [limit a role to a deeper page](/docs/how-to/limit-an-editor), use the CLI or API.
- **Recovery link…** helps an active user who is locked out, either by email or via a shareable link.
- **Resend invitation…** and **Revoke invitation…** apply to users who have not signed in yet.
- **Disable…** signs the user out everywhere and invalidates unused links until someone clicks **Enable…**.
- **Delete…** permanently removes the account while keeping an anonymous ID in audit history.

Inviting, recovering, changing roles, enabling, and deleting may prompt you to verify your identity first. After verifying, you return to the form with your input intact; nothing is submitted until you confirm. Draft form input is kept only for your session and cleared on sign-out.

## Connected apps

**Connected apps** lists external clients acting on behalf of users (such as MCP hosts and the CLI) and who each app acts for. Click **Revoke** to cut off an app within seconds. This tab requires `tokens.manage`.

Users manage their own passkeys and connected apps in **Settings** (from their avatar at the bottom of the panel). See [Security](/docs/topics/security) for details on sign-in, passkeys, and roles.

Source: https://getaronia.com/docs/editor-guide/people
