# The assistant writes as the person's own client, into a changeset per conversation, and withholds personal data

The admin assistant ([ADR 0034](0034-the-admin-assistant-runs-in-the-host.md), [08](../spec/08-agents.md#the-admin-assistant-m22))
acts for the person who is talking to it, on content that may hold instructions it should not follow and personal
data its provider should not see. Four parts are hard to reverse.

1. **It acts as the person through a client of its own.** Its actor is the person's user, the client
   `aronia-assistant` (first party, an agent), and the session the turn's token names. No token is minted: the tools run
   in process through the executor with that actor, so every rule (grants and their limits, field permissions, leases,
   validation, confirmations) applies as it does to the person's other agents. A revoked session or a lost right
   refuses the next tool call. It appears in no list of connections, since nothing was granted to an outside client.
2. **Its writes go into a changeset per conversation.** The first write of a conversation creates a changeset (kind
   `agent`, titled from the request, the summary in its description); the person may instead choose, when starting a
   conversation, an existing changeset they may write to. The loop sets the target on every write; the model never
   chooses it, and never writes the shared draft. Unpublishing, deleting and restoring are recorded in that changeset,
   as for every agent. What the assistant did is one reviewable, discardable unit, and content that misleads the model
   (prompt injection) can reach a draft, never a published page.
3. **People publish and approve.** The assistant has no tool to publish, schedule, approve or change the platform
   (schema, tokens, webhooks, jobs, people). It may request a review. The person publishes its changeset through the
   ordinary flow, so approvals, step-up and four-eyes apply unchanged; the person whose assistant wrote a change is its
   author.
4. **`[PersonalData]` is withheld from the model, and writes to it are refused, in the core.** Unless the host opts in
   (`Aronia:Assistant:SendPersonalData`), the actor carries "personal data withheld": every authoring read it makes
   leaves those fields out (titles and search snippets taken from them included) and says which were left out, and
   every write that names one is refused (`fieldWithheld`) at the core's field check, which every write path passes
   (`EntryWrites.CheckFieldPermissions`). `[PersonalData]` is only allowed on an entry type's own fields (ARN0028), so a
   withheld field is never inside a value the model could replace whole. Writes are patches, so a field the model
   doesn't name keeps its value; copies made on the server (restoring a version, duplicating, rebasing a changeset)
   carry the stored values, never what the model saw.

## Considered options

- **Writing into the person's layer** (the shared draft or the changeset they are in). The most natural in the editor,
  but model output would land in the shared draft colleagues and previews read, and an injected instruction would be one
  publish away from live.
- **Proposals only** (the assistant suggests patches, the editor applies them in the form). Safe, but it does nothing
  across entries and nothing in the full-screen preview, which is the reason to build it.
- **A placeholder value in place of personal data.** The model would see `[withheld]` and could write it back, and a
  replacement of the whole field would erase the real value. Leaving the field out and refusing writes to it has no
  such path.
- **Withholding in the package only.** A filter around the tools' results would miss a read path added later; a rule on
  the actor in the core holds for every operation, and the remote MCP server could use it too.
- **Withholding members-only content as well.** It is the site's own material, which the person can read and the
  assistant is there to edit; the spec says plainly that content goes to the configured provider.

## Consequences

- With withholding on, the assistant can't fill in an email or a name in a `[PersonalData]` field even when asked; the
  person does that in the form. An author whose name is personal data reaches the model by its type and id.
- The property suite gains a withholding actor: no write it makes ever changes a `[PersonalData]` value.
- Four-eyes treats assistant-written changes as the person's: they need someone else's approval.
