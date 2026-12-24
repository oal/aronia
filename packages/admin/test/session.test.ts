import { describe, expect, it } from "vitest";
import { authoringFor, uploaderFor } from "../src/api.js";
import { forgetIntents, keepIntent, takeKept, type IntentKind } from "../src/model/intents.js";
import { parseSessionToken, Session, SignInRequired, signInUrl, type SessionEnvironment } from "../src/session.js";

function env(answers: Response[], now: { t: number }) {
  const posted: { url: string; body: string | null }[] = [];
  const navigated: string[] = [];
  const environment: SessionEnvironment = {
    fetch: async (url, init) => {
      posted.push({ url: String(url), body: typeof init?.body === "string" ? init.body : null });
      return answers.shift()!;
    },
    now: () => now.t,
    location: () => "/admin/changesets/c1?x=1",
    navigate: (url) => navigated.push(url),
  };
  return { environment, posted, navigated };
}

const token = (n: number, user = "u") =>
  new Response(JSON.stringify({ access_token: `aro_${n}`, expires_in: 900, csrf: "c", user: { id: user, name: null, email: null }, session: { method: "passkey" } }), { status: 200 });

describe("Session", () => {
  it("keeps a token until a minute before it expires, then asks for another", async () => {
    const now = { t: 0 };
    const { environment, posted } = env([token(1), token(2)], now);
    const session = new Session(environment);
    expect(await session.token()).toBe("aro_1");
    now.t = 800_000;
    expect(await session.token()).toBe("aro_1");
    now.t = 850_000;
    expect(await session.token()).toBe("aro_2");
    expect(posted.map((p) => p.url)).toEqual(["/auth/session/token", "/auth/session/token"]);
  });

  it("shares one request between concurrent callers", async () => {
    const { environment, posted } = env([token(1)], { t: 0 });
    const session = new Session(environment);
    expect(await Promise.all([session.token(), session.token(), session.token()])).toEqual(["aro_1", "aro_1", "aro_1"]);
    expect(posted).toHaveLength(1);
  });

  it("goes to the sign-in page, back to where it was, without a session", async () => {
    const { environment, navigated } = env([new Response(JSON.stringify({ error: "no_session" }), { status: 401 })], { t: 0 });
    await expect(new Session(environment).token()).rejects.toBeInstanceOf(SignInRequired);
    expect(navigated).toEqual([signInUrl("/admin/changesets/c1?x=1")]);
    expect(signInUrl("/admin/changesets/c1?x=1")).toBe("/auth/signin?return=%2Fadmin%2Fchangesets%2Fc1%3Fx%3D1");
  });

  it("signs out with the session's CSRF value, forgetting every user's recent entries in this browser", async () => {
    const { environment, posted, navigated } = env([token(1), new Response(null, { status: 204 })], { t: 0 });
    const session = new Session(environment);
    await session.token();
    localStorage.setItem("aronia:recent:ola@example.com", "[]");
    localStorage.setItem("aronia:recent:kari@example.com", "[]");
    localStorage.setItem("aronia:recent", "[]");
    localStorage.setItem("aronia:preview-device", "phone");
    await session.signOut();
    expect(Object.keys(localStorage).filter((k) => k.startsWith("aronia:recent"))).toEqual([]);
    expect(localStorage.getItem("aronia:preview-device")).toBe("phone");
    localStorage.clear();
    expect(posted[1]).toEqual({ url: "/auth/signout", body: JSON.stringify({ csrf: "c" }) });
    expect(navigated).toEqual(["/auth/signin?return=%2Fadmin%2F"]);
    expect(session.info).toBeNull();
  });

  it("forgets what the tab was to do after stepping up when the person signs out", async () => {
    const kinds: IntentKind[] = ["approve", "run", "people"];
    const session = new Session(env([token(1), new Response(null, { status: 204 })], { t: 0 }).environment);
    await session.token();
    const kept = kinds.map((kind) => ({ kind, nonce: keepIntent(kind, "u", { comment: "Looks good" }).nonce }));
    expect(Object.keys(sessionStorage).filter((k) => k.endsWith("-intent"))).toHaveLength(3);
    await session.signOut();
    expect(Object.keys(sessionStorage).filter((k) => k.endsWith("-intent"))).toEqual([]);
    for (const { kind, nonce } of kept) expect(takeKept(kind, "u", nonce)).toBeNull();
  });

  it("gives what was kept to its own user only, once, and keeps nothing without one", () => {
    const kept = () => Object.keys(sessionStorage).filter((k) => k.endsWith("-intent"));
    for (const other of ["someone-else", "", null]) {
      const { nonce } = keepIntent("run", "u", { job: "demo.report" });
      expect(takeKept("run", other, nonce)).toBeNull();
      expect(takeKept("run", "u", nonce)).toBeNull();
    }
    const unowned = keepIntent("run", null, { job: "demo.report" });
    expect(kept()).toEqual([]);
    expect(takeKept("run", null, unowned.nonce)).toBeNull();
    const own = keepIntent("run", "u", { job: "demo.report" });
    expect(takeKept("run", "u", own.nonce)).toMatchObject({ job: "demo.report", owner: "u" });
    keepIntent("run", "u", { job: "demo.report" });
    forgetIntents();
    expect(kept()).toEqual([]);
  });

  it("drops the page when the next token is somebody else's, and repeats nothing as them", async () => {
    for (const send of [
      (session: Session, host: typeof fetch) => authoringFor(session, host).call("entries.update", { entry: "e1", set: { heading: "Ola's words" } }),
      (session: Session, host: typeof fetch) => uploaderFor(session, host)(new File(["x"], "a.txt")),
    ]) {
      const { environment, navigated } = env([token(1), token(2, "nora"), token(3, "nora")], { t: 0 });
      const drops: string[] = [];
      const session = new Session({ ...environment, drop: () => drops.push(navigated.join()) });
      sessionStorage.setItem("aronia:working-in", "c1");
      const sent: (string | null)[] = [];
      const host: typeof fetch = async (_, init) => {
        sent.push(new Headers(init?.headers).get("authorization"));
        return new Response(null, { status: 401 });
      };
      await expect(send(session, host)).rejects.toBeInstanceOf(SignInRequired);
      await expect(send(session, host)).rejects.toBeInstanceOf(SignInRequired);
      expect(sent).toEqual(["Bearer aro_1"]);
      // The page went first, once, then the same address opens again for whoever is signed in now.
      expect(drops).toEqual([""]);
      expect(navigated).toEqual(["/admin/changesets/c1?x=1"]);
      expect(session.info).toBeNull();
      expect(sessionStorage.getItem("aronia:working-in")).toBeNull();
    }
  });

  it("goes on when the same person signed in again, and not when somebody else did after the session ended", async () => {
    const now = { t: 0 };
    const { environment, navigated } = env([token(1), new Response(null, { status: 401 }), token(2), new Response(null, { status: 401 }), token(3, "nora")], now);
    const session = new Session(environment);
    await session.token();
    await expect(session.refresh()).rejects.toBeInstanceOf(SignInRequired);
    expect(await session.token()).toBe("aro_2");
    await expect(session.refresh()).rejects.toBeInstanceOf(SignInRequired);
    navigated.length = 0;
    await expect(session.token()).rejects.toBeInstanceOf(SignInRequired);
    expect(navigated).toEqual(["/admin/changesets/c1?x=1"]);
  });

  it("tells the browser's other tabs of a sign-out, which drop their page, and only once the host has ended the session", async () => {
    const tabs = [
      env([token(1), new Response(null, { status: 503 }), new Response(null, { status: 204 })], { t: 0 }),
      env([token(2)], { t: 0 }),
    ];
    const drops: number[] = [];
    const [here, other] = tabs.map(({ environment }, i) => new Session({ ...environment, drop: () => drops.push(i) })) as [Session, Session];
    const stops = [here.followSignOut(), other.followSignOut()];
    await here.token();
    await other.token();
    await expect(here.signOut()).rejects.toThrow("503");
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(await other.token()).toBe("aro_2");
    await here.signOut();
    await expect.poll(() => tabs[1]!.navigated).toEqual(["/auth/signin?return=%2Fadmin%2F"]);
    expect(drops).toEqual([1]);
    await expect(other.token()).rejects.toBeInstanceOf(SignInRequired);
    expect(tabs[1]!.posted).toHaveLength(1);
    for (const stop of stops) stop();
  });

  it("refuses a malformed token answer", () => {
    expect(parseSessionToken({ access_token: "x" }, 0)).toBeNull();
  });
});
