// A scripted model for the admin assistant's browser run (scripts/e2e-admin.sh, E2E_ONLY=m22b): an OpenAI-compatible
// Chat Completions endpoint on loopback (`POST /v1/chat/completions`, streamed) that the sample host's `openai` client
// talks to as it would to a real provider. It decides from the conversation alone, so the run needs no key and no network:
//
// - "… shorter" with something pointed at in the turn's context (M22-C, the full-screen preview): get_entry on the pointed
//   entry, then (after a pause, so a run can watch the turn mid-way) update_entry setting the pointed field to its first
//   half (by words), then says what it did;
// - "… shorter" with an entry in the turn's context: get_entry on it, then update_entry with its summary cut to its first
//   sentence (or first words), then says what it did;
// - "Delete … {uuid}": delete_entry on that id, which the host turns into a confirmation; after the person's answer it
//   says what happened (applied, declined, or refused);
// - anything else: a short answer saying what it can do.
//
// Text streams a few words at a time. Usage: node scripts/assistant-model.mjs <port>
import { createServer } from "node:http";

const port = Number(process.argv[2] ?? 3293);
let calls = 0;
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/** The turn's context and the person's words from a user message (`<context>{json}</context>` then the request). */
function readUser(content) {
  const text = typeof content === "string" ? content : Array.isArray(content) ? content.map((c) => c.text ?? "").join("\n\n") : "";
  const match = text.match(/<context>\s*([\s\S]*?)\s*<\/context>/);
  let context = {};
  try {
    context = match ? JSON.parse(match[1]) : {};
  } catch {
    context = {};
  }
  return { context, request: text.replace(/<context>[\s\S]*?<\/context>/, "").trim() };
}

/** What a summary becomes: its first sentence, else its first eight words. */
function shorten(text) {
  const plain = String(text ?? "").trim();
  const sentence = plain.match(/^.*?[.!?](?=\s|$)/)?.[0];
  if (sentence && sentence.length < plain.length) return sentence;
  const words = plain.split(/\s+/).filter(Boolean);
  return words.length > 8 ? `${words.slice(0, 8).join(" ")}.` : `${plain.replace(/[.!?]*$/, "")} – in short.`;
}

/** What a pointed heading becomes: its first half, by words (at least one word fewer). */
function halve(text) {
  const words = String(text ?? "").trim().split(/\s+/).filter(Boolean);
  if (words.length <= 1) return words.join(" ");
  return words.slice(0, Math.max(1, Math.min(words.length - 1, Math.ceil(words.length / 2)))).join(" ").replace(/[,:;–-]+$/, "");
}

/** The turn's context: the last user message's, the one the person's request came with. */
function lastContext(messages) {
  const user = [...messages].reverse().find((m) => m.role === "user");
  return user ? readUser(user.content).context : {};
}

/** What the model does next: say something, or call a tool. */
function decide(messages) {
  const last = messages[messages.length - 1];
  if (last?.role === "user") {
    const { context, request } = readUser(last.content);
    const id = request.match(/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/i)?.[0];
    if (/delete|slett/i.test(request) && id) return { say: "I'll delete it in the changeset; you'll be asked first.", call: { name: "delete_entry", arguments: { entry: id } } };
    const pointed = context.pointed;
    if (/shorter|shorten|kortere/i.test(request) && pointed && typeof pointed.entry === "string") {
      return { say: `Looking at the ${pointed.field ?? "field"} you pointed at.`, call: { name: "get_entry", arguments: { entry: pointed.entry, ...(pointed.locale ? { locale: pointed.locale } : {}), select: pointed.path.split(/[.[]/)[0] } } };
    }
    if (/shorter|shorten|kortere/i.test(request) && typeof context.entry === "string") {
      return { call: { name: "get_entry", arguments: { entry: context.entry, ...(context.locale ? { locale: context.locale } : {}), select: "summary" } } };
    }
    return { say: "In this scripted run I can make the open entry's summary **shorter**, or **delete** an entry by its id." };
  }
  if (last?.role === "tool") {
    const asked = [...messages].reverse().find((m) => m.role === "assistant" && Array.isArray(m.tool_calls));
    const call = asked?.tool_calls?.[0];
    const name = call?.function?.name;
    const args = JSON.parse(call?.function?.arguments || "{}");
    let result = {};
    try {
      result = JSON.parse(last.content);
    } catch {
      result = {};
    }
    if (result.error) return { say: `That was refused: ${result.error.message ?? result.error.reason}.` };
    const pointed = lastContext(messages).pointed;
    if (name === "get_entry" && pointed && typeof pointed.path === "string") {
      const now = typeof pointed.value === "string" ? pointed.value : (result.fields?.[pointed.path] ?? "");
      return { delay: 1500, call: { name: "update_entry", arguments: { entry: args.entry, ...(args.locale ? { locale: args.locale } : {}), set: { [pointed.path]: halve(now) } } } };
    }
    if (name === "update_entry" && pointed && typeof pointed.path === "string") {
      return { say: `I made the ${String(pointed.field ?? "field").toLowerCase()} shorter:\n\n> ${args.set?.[pointed.path] ?? ""}\n\nThe preview now shows the assistant's changeset; publish it from the changeset's page when it looks right.` };
    }
    if (name === "get_entry") {
      const summary = shorten(result.fields?.summary ?? result.sys?.title ?? "");
      return { call: { name: "update_entry", arguments: { entry: args.entry, ...(args.locale ? { locale: args.locale } : {}), set: { summary } } } };
    }
    if (name === "update_entry") {
      return { say: `I shortened the summary of **${result.entry?.sys?.title ?? "the entry"}** to:\n\n> ${args.set?.summary ?? ""}\n\nIt is in the assistant's changeset; open it to review and publish.` };
    }
    if (name === "delete_entry") {
      if (result.declined) return { say: "Kept it: nothing was deleted." };
      if (result.expired) return { say: "The question expired, so nothing was deleted. Ask again if you still want it gone." };
      return { say: `Deleted **${result.entry?.sys?.title ?? "it"}** in the changeset. It goes from the site when you publish the changeset.` };
    }
    return { say: "Done." };
  }
  return { say: "Hello." };
}

async function stream(res, decision, model) {
  res.writeHead(200, { "content-type": "text/event-stream", "cache-control": "no-store" });
  if (decision.delay) {
    // Keep-alives while it "thinks", as a provider sends them.
    for (let waited = 0; waited < decision.delay; waited += 250) {
      res.write(": thinking\n\n");
      await sleep(250);
    }
  }
  const id = `chatcmpl-${++calls}`;
  const send = (chunk) => res.write(`data: ${JSON.stringify({ id, object: "chat.completion.chunk", model, ...chunk })}\n\n`);
  send({ choices: [{ index: 0, delta: { role: "assistant", content: "" } }] });
  if (decision.say) {
    const words = decision.say.split(/(?<=\s)/);
    for (let i = 0; i < words.length; i += 2) {
      send({ choices: [{ index: 0, delta: { content: words.slice(i, i + 2).join("") } }] });
      await sleep(35);
    }
  }
  if (decision.call) {
    send({ choices: [{ index: 0, delta: { tool_calls: [{ index: 0, id: `call_${calls}`, type: "function", function: { name: decision.call.name, arguments: "" } }] } }] });
    send({ choices: [{ index: 0, delta: { tool_calls: [{ index: 0, function: { arguments: JSON.stringify(decision.call.arguments) } }] } }] });
  }
  send({ choices: [{ index: 0, delta: {}, finish_reason: decision.call ? "tool_calls" : "stop" }] });
  send({ choices: [], usage: { prompt_tokens: 2400, completion_tokens: 60, prompt_tokens_details: { cached_tokens: 1800 } } });
  res.write("data: [DONE]\n\n");
  res.end();
}

createServer((req, res) => {
  if (req.method === "GET" && req.url === "/health") {
    res.writeHead(200).end("ok");
    return;
  }
  if (req.method !== "POST" || !req.url?.endsWith("/chat/completions")) {
    res.writeHead(404).end();
    return;
  }
  let body = "";
  req.on("data", (d) => (body += d));
  req.on("end", () => {
    let parsed;
    try {
      parsed = JSON.parse(body);
    } catch {
      res.writeHead(400).end();
      return;
    }
    const decision = decide(parsed.messages ?? []);
    console.error(`model: ${decision.call ? `call ${decision.call.name}` : "say"} (after ${parsed.messages?.at(-1)?.role ?? "nothing"})`);
    void stream(res, decision, parsed.model ?? "scripted");
  });
}).listen(port, "127.0.0.1", () => console.error(`the scripted model listens on http://127.0.0.1:${port}/v1`));
