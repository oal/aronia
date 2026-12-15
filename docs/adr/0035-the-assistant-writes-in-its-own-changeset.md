# The assistant writes as the person's own client, into a changeset per conversation

The admin assistant ([ADR 0034](0034-the-admin-assistant-runs-in-the-host.md), [08](../spec/08-agents.md#the-admin-assistant-m22))
acts for the person who is talking to it, on content that may hold instructions it should not follow. Three parts are
hard to reverse; a fourth, about personal data, is deliberately modest.

1. **It acts as the person through a client of its own.** Its actor is the person's user, the client
   `aronia-assistant` (first party, an agent), and the session the turn's token names. No token is minted: the tools run
   in process through the executor with that actor, so every rule (grants and their limits, field permissions,
   validation, confirmations) applies as it does to the person's other agents. The turn checks the session and reads the
   person's rights again before every step, so signing out or a revoked session ends it and a right taken away is gone. It appears in no list of connections, since nothing was
   granted to an outside client.
2. **Its writes go into a changeset per conversation.** The first write of a conversation creates a `named` changeset
   owned by the person, titled from the request, with the request (cut at 500 characters) in the description. It is not the `agent` kind, which
   is one per person and client (the fallback target of an agent's untargeted writes; the database allows one open).
   Its writes are recorded with the assistant's actor, so the approval rules for agents' work and four-eyes treat them
   as an agent's. The person may instead choose an open changeset they may write to, which then has the assistant
   among its authors. The loop sets the target of every write; the model never chooses it and never writes the shared
   draft. The core holds it there too: its writes' actor is confined to the changeset, so a module's tool can't write
   content elsewhere. What the assistant did is one reviewable, discardable unit, and content that misleads the model (prompt
   injection) can reach a draft, never a published page.
3. **People publish and approve.** The assistant has no tool to publish, schedule, approve, abandon or change the
   platform. It may request a review. A confirmation its dry run asks for goes to the person (Apply or Don't), and the
   host keeps the confirm token: neither the model nor the browser holds it.
4. **The person's own leases don't stand in its way.** A lease held by the same user (their open form, their full-screen
   preview) neither warns nor refuses the assistant's writes; other people's leases do, as for any writer.

**Personal data is withheld where it is simple, not everywhere.** Unless the host turns it off, entry reads through
`EntryLoader` leave `[PersonalData]` fields out for the assistant's actor and say which were left out, and a pointed
field's value is read by the host as the assistant's actor (the admin sends only where the person pointed), so it is
withheld the same way. Write results (the changes, the undo) and conflict markers leave
the values out in the same way. Nothing stands in for a withheld value, so the model has nothing
to write back, and writes are patches, so a field it doesn't name keeps its value. Titles, search snippets, validation
messages, diffs and slugs are sent as they are. Whether the content may go to the configured provider at all (most
offer zero data retention) is the operator's decision, and the docs say so.

## Considered options

- **Writing into the person's layer** (the shared draft or the changeset they are in). The most natural in the editor,
  but model output would land in the shared draft colleagues and previews read, and an injected instruction would be
  one publish away from live.
- **Proposals only** (the assistant suggests patches, the editor applies them in the form). Safe, but it does nothing
  across entries and nothing in the full-screen preview, which is the reason to build it.
- **The `agent` kind with a conversation in its owner key.** It would keep agents' changesets one kind, but the kind's
  rule (one open per person and client, the target of untargeted writes) is what makes MCP hosts' work predictable;
  bending it for the assistant would make that rule depend on the client.
- **Withholding personal data on every path, refusing writes to it in the core.** Titles are stored and read by find,
  search and the tree; validation messages and diffs carry values; a write check would refuse restoring a version.
  Each path is a place to get wrong, for a protection the provider's data policy and the operator's choice give better.
- **A placeholder in place of a withheld value.** The model could write it back over the real one.

## Consequences

- Assistant changesets are ordinary named changesets: listed, previewed, edited, abandoned and published like any
  other. Abandoned conversations leave them open; the panel asks on New conversation, and the Changesets list can
  filter them out.
- A changeset the person chooses for a conversation needs the approvals agents' work needs once the assistant writes
  to it, and loses an approval it had.
- Four-eyes treats assistant-written changes as the person's: they need someone else's approval.
- With withholding on, the assistant can still set a `[PersonalData]` field when asked, without having seen its old
  value.
