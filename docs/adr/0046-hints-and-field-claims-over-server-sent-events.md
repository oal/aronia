# Hints and field claims over server-sent events

Two people in one entry kept each other out: an edit lease covered the whole form, and others learned of a change up to 30 seconds late.
We wanted people to work side by side in one entry and see each other's work as it is saved. There were three ways:

1. **Co-editing in every field, with a CRDT.** It needs a document format beside the draft, a server that merges, and a new answer for
   history, approvals and agents' patches.
2. **WebSockets or SignalR.** They carry traffic both ways, for a feed that goes one way. Writes already have an API with permissions,
   idempotency and audit.
3. **Hints over server-sent events, and a claim on each field.** Hints go one way, and the admin already reads a streaming answer with
   `fetch` and a bearer token (the assistant's), so the feed needs no second way to connect or sign in.

## Decision

The third.

- **The host sends hints, never content.** A hint says what changed, where and by whom. The admin then reads it through the ordinary
  operations, so access rules have one place and a lost hint loses nothing but time.
- **People claim a field, not the form.** A claim is an edit lease on one top-level field, the unit that drafts already merge by. A
  formatted text and a component list are one field each. A lease on the whole part remains for API clients, agents and changes to a
  part's structure.
- **Presence is state that expires, not history.** It has its own table, in Postgres and SQLite, where each row has the time it lapses. It
  writes no events: a report every 15 seconds from every open form would fill the log with nothing worth keeping.

## Consequences

- Two people cannot write in the same formatted text at once.
- Every replica reads the event log for its own streams. No replica needs to know another's connections.
- Each hint is filtered when it is sent, by the access its connection had when last checked. It is checked again every 30 seconds, so
  hints can go on for that long after a role is lost or a token revoked. A revoked token then ends its stream.
- A stream that was cut resumes from the last event it had. One that missed too much is told to read everything again.
- A browser's tabs share one stream, since the host limits how many a token and a replica have. Without a stream the admin reads again
  every 30 seconds.
- An agent's presence comes from its writes, so an agent that only reads is never shown.
- Reordering a component list waits for everyone with a claim in the part.
- Leases stay advisory by default. A claim keeps another person's form out of the field, and gives an API client a warning.
