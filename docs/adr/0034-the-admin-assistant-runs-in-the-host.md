# The admin assistant runs in the host, on a model the host configures, and keeps no conversations

Editors without an assistant of their own (a Claude or ChatGPT subscription and an MCP host) had no way to ask for
content work in words; the remote MCP server serves only those who bring one. The admin assistant
([08](../spec/08-agents.md#the-admin-assistant-m22), M22) is an agent built into the admin, optional, that a site's owner
pays for with their own model provider key. Its reason to exist beyond remote MCP is where it sits: it knows the page,
entry, layer and the element clicked in the full-screen preview, and the preview shows its changes as it makes them.
01 listed "an embedded AI chat with conversation storage" as a non-goal; this narrows that to the storage. Five parts
are hard to reverse.

The full-screen preview and its bar are superseded by [ADR 0045](0045-one-stage-for-browsing-editing-and-reviewing.md): the assistant is a tab of the
admin's panel, and pointing is done on the stage. The rest stands.

1. **An optional package, with its UI in the admin.** `Aronia.Assistant` (`cms.AddAssistant()`) holds the server side:
   the loop, the model clients, its endpoint, its options and its two tables. The admin's own bundle holds the panel and
   the full-screen preview's bar, shown only when the host's `aronia-config` says the assistant is on; pointing at the
   page is a feature of the preview overlay (`@aronia-cms/preview`), so a front end gets it by updating that package. A
   host without the package makes no model calls, has no key to configure and shows nothing. The UI does not wait for a
   public admin extension API: that is a separate commitment, made when plugin field editors need it
   ([13](../spec/13-admin.md#later)).
2. **The loop runs in the host, one stateless turn per request.** The admin posts the conversation and the turn's
   context to `POST /api/authoring/v1/assistant/turns` with its session-bound token
   ([ADR 0025](0025-the-admin-calls-the-authoring-api-with-session-bound-tokens.md)) and reads server-sent events back. The
   host calls the model, runs the tools in process through the executor, and repeats until the model answers, a step
   needs the person's confirmation, or a limit is reached. Nothing of the turn outlives the request but what a
   confirmation's answer did, kept in memory for a while so one sent again is answered truthfully. A person has one
   running turn at a time, held by a short renewed lease in a table rather than a lock on a connection, which would have
   to stay open through the model's answer ([08](../spec/08-agents.md#one-turn-at-a-time)).
3. **The conversation lives in the browser tab.** The admin keeps it in `sessionStorage` (it survives a reload and dies
   with the tab) and sends it with each turn. The host checks its shape and size but trusts it only as the model's
   context: what the assistant may do is the actor's. The host stores no conversation, prompt or answer: only token
   counts per person and day, for budgets, and who has a turn running. What lasts is the changeset the assistant wrote, whose description carries the
   conversation's first request (cut at 500 characters).
4. **The model is the host's, through Microsoft.Extensions.AI's `IChatClient`.** Two protocols are built in, over plain
   HTTP as vector search's generators are ([ADR 0026](0026-vector-search-on-pgvector-with-microsoft-extensions-ai.md)):
   `anthropic` (the Messages API) and `openai` (Chat Completions, which covers Azure OpenAI, OpenRouter, Ollama and vLLM
   through the endpoint). The endpoint, model and key are host configuration (secrets, environment), never stored in the
   database, never sent to the browser, never logged; requests go through `SafeHttp`, so a model server on a private
   network needs `AllowPrivateNetwork`, as vector search's do. A host that wants another provider registers its own
   `IChatClient`. The loop is ours, not `FunctionInvokingChatClient`: it stops for confirmations, counts every step
   against the limits, and reports each tool call and each entry written as an event.
5. **Requests are built for prompt caching.** The tools and the system text form a prefix that is byte-identical for
   every person and conversation on the host until the next deploy or schema change; everything per person or per turn
   goes after it, and the conversation is only ever appended to. Building our own two clients is what makes this ours to
   guarantee: the cache markers, their place and the request's bytes are decided by Aronia and pinned by tests, not by
   an adapter.

## Considered options

- **The loop in the browser, the host proxying model calls.** The key stays on the host either way, but the tools would
  be Authoring API calls from the page with a protocol of their own between the page and the proxy, the proxy would be
  an open relay to the provider for anyone with a session, and nothing else (a future surface, a test) could reuse the
  loop.
- **An existing harness (Pi's `pi-ai` and `pi-agent-core`).** Its provider layer expects to hold the key where it runs
  (the browser here), and its loop is the easy part; the hard parts (tools from the catalog, confirm tokens, changesets,
  the preview, the cache layout) are Aronia's either way. A fast-moving dependency for little.
- **The vendors' SDKs** (Anthropic's and OpenAI's .NET SDKs both implement `IChatClient`). Less code to write, but two
  vendor dependencies in every host that adds the package, and where the cache markers go and how the request is
  serialized would be the adapters' to decide. Plain HTTP for two documented protocols is small, as it was for
  embeddings.
- **Conversations stored on the host.** History across devices, but the host would keep content, personal data and
  people's requests in a new store with its own retention, export and deletion rules, which is what 01 ruled out.
- **Keys set in the admin** (stored encrypted with Data Protection). Friendlier, but a secret in the database, a
  settings page and a platform permission for it; configuration is where every other secret of the host lives.
- **A public admin extension API first**, the assistant as its first user. A versioned public surface (slots, the
  session's client, i18n, a shared React through an import map under the CSP) is hard to take back; the assistant alone
  doesn't justify it.

## Consequences

- An endpoint under the Authoring API that is not an operation: it changes nothing itself (every change it causes is an
  operation through the executor), it streams, and only a session-bound token may call it, so an outside agent can't
  spend the host's model budget. - Reloading keeps a conversation; another tab or device doesn't have it. A long
  conversation costs more per turn, so past a limit the panel offers to start a new one rather than rewriting
  history (which would break the cache). - Restored mode turns the assistant off, as it does every outbound call. - The
  host's model usage is the site owner's cost; budgets, a rate-limit policy and a step limit per turn are part of the
  first cut, not an afterthought.