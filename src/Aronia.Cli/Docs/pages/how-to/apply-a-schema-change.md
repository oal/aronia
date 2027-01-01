# Apply a schema change

Inspect a schema plan, approve destructive steps, and roll out a changed content model without downtime.

> **At a glance**
>
> Non-destructive schema changes apply automatically at startup. Destructive changes pause writes until you approve and apply the plan.
>
> - A destructive step holds the whole plan in `schemaPending`. Reads keep serving the previous schema while authoring writes return `503 schemaPending` ([applying plans and rolling deploys](/docs/how-to/apply-a-schema-change#applying-plans-and-rolling-deploys)).
> - In development, run `dotnet aronia schema apply --allow-destructive`. In staging and production, approve the plan hash with `dotnet aronia schema approve`, then run `dotnet aronia schema apply --plan <planHash>`.
> - Run `dotnet MySite.Cms.dll schema check` against the database before deploying to catch a refused plan or a throwing `[Computed]` getter without starting the host.
> - An unapplicable step stops the host from starting. During rolling deploys, a host behind an incompatible change refuses writes with `schemaAhead`, and a diverged replica refuses to start.
> - Verify with `dotnet aronia schema status` and `GET /api/query/v1/health` that nothing is pending and writes work again.

Roll out a changed [content model](/docs/topics/content-model) without stopping the site by reading the schema plan, approving any destructive steps, and applying it. Build the model project first so it writes `aronia.schema.json` and `aronia.graphql`. For how plan steps are classified, see [Schema migrations](/docs/topics/schema-migrations).

You need:

- Access to the host's database and the `dotnet aronia` CLI.
- A built model project with `aronia.schema.json` committed.
- A passkey to approve destructive plans outside development. Running `dotnet aronia schema approve` opens an approval page where you step up with a passkey and approve the plan hash in the browser.

## Applying plans and rolling deploys

In development, a non-destructive plan applies automatically on startup and hot reload.

> **Warning: A destructive step holds the whole plan in schemaPending**
>
> If a plan has any destructive step, Aronia holds the entire plan in `schemaPending`, including its non-destructive steps, until you run `dotnet aronia schema apply --allow-destructive`.

In staging and production, a non-destructive plan applies automatically on startup under a lock so only one replica applies it. A plan with a destructive step waits for approval:

1. The host starts in `schemaPending`, and `GET /api/query/v1/health` reports `schemaPending`. The Query API keeps serving the previously applied schema while authoring writes pause with `503 schemaPending`.
2. Run `dotnet aronia schema plan` to inspect every step and affected entry count.
3. Run `dotnet aronia schema approve` to open the approval page, step up with a passkey, and approve the plan hash in the browser.
4. Run `dotnet aronia schema apply --plan <planHash>` to apply the approved plan.

In development, apply a destructive plan with:

```sh
dotnet aronia schema apply --allow-destructive
```

If a host starts while another operation holds what its plan needs, such as a long publish on an older host, it waits for that operation to finish. It does not time out after `Aronia:Storage:EntriesWait`. Startup probes and deploy health timeouts still apply, so allow enough time for your longest publish.

Content that an older host saves while the new host applies its plan counts too. A removal that previously had nothing to remove can become destructive and wait for approval.

To catch a refused plan or a throwing getter before deploying, run `dotnet MySite.Cms.dll schema check` against the database. It evaluates the schema plan and every published entry with `[Computed]` properties without starting the host or writing to the database. See [Check the schema before a deploy](/docs/how-to/check-before-deploy).

### When a plan cannot apply

In any environment, a plan with a step Aronia cannot apply stops the host from starting. Revert the model change or use [expand/contract](/docs/topics/schema-migrations#safe-schema-evolution-expand-contract).

Aronia refuses a plan that rebuilds published documents if a `[Computed]` getter throws for any entry. The refusal covers every failing type. For each failing type, it names the failing fields, counts the affected entries, lists the first five, and names the exception type. Fix and publish those entries on a host running the currently applied model, or update the getter to handle the value. See [Computed properties](/docs/ref/field-types#computed-properties).

During rolling deploys, running hosts follow compatible changes. If a host's manifest trails an incompatible change in the database, it refuses writes with `schemaAhead` and reports not-ready. A replica whose manifest has diverged refuses to start and prints a diagnostic naming the conflicting steps.

## Check that it worked

- `dotnet aronia schema status` shows nothing pending.
- `GET /api/query/v1/health` no longer reports `schemaPending`, and authoring writes work again.
- The host started without an unapplicable-step error, and each replica reports ready.

Source: https://getaronia.com/docs/how-to/apply-a-schema-change
