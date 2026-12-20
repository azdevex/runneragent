import { DurableObject } from "cloudflare:workers";
import { accessToken, createSession, decryptBody, deleteMessage, deleteSession, finishRequest, nextMessage, seal, unseal, type AgentIdentity, type Session } from "./agent.ts";

export interface ListenerEnv { AGENTS: DurableObjectNamespace; ANCHORS: DurableObjectNamespace; STORE_KEY: string; AGENT_ORG: string; AGENT_POOL_ID: string; AUTO_RUN?: string; SELF_URL: string; ADMIN_KEY: string }
const json = (o: unknown, status = 200) => new Response(JSON.stringify(o), { status, headers: { "content-type": "application/json" } });
const UNCLAIMED_MS = 24 * 3600_000;

/** One synthetic agent: owns a session in the pool, long-polls, hands each job message to the anchor store and finishes the request at once. */
export class AgentDO extends DurableObject<ListenerEnv> {
  async fetch(req: Request): Promise<Response> {
    const path = new URL(req.url).pathname, st = this.ctx.storage;
    if (path === "/init") {
      const { identity } = JSON.parse(await req.text());
      await st.put({ identity: await seal(this.env.STORE_KEY, JSON.stringify(identity)), running: true });
      await st.setAlarm(Date.now());
      return json({ ok: true });
    }
    if (path === "/start") { await st.put("running", true); await st.delete("errors"); await st.setAlarm(Date.now()); return json({ ok: true }); }
    if (path === "/stop") {
      await st.put("running", false);
      await st.deleteAlarm();
      await this.closeSession();
      return json({ ok: true });
    }
    if (path === "/status") return json({ running: await st.get("running"), session: !!(await st.get("session")), polls: (await st.get("polls")) || 0, messages: (await st.get("messages")) || 0, lastError: (await st.get("lastError")) || null, errors: (await st.get("errors")) || [] });
    return json({ error: "not found" }, 404);
  }

  private async identity(): Promise<AgentIdentity | null> {
    const s = (await this.ctx.storage.get("identity")) as string | undefined;
    return s ? (JSON.parse(await unseal(this.env.STORE_KEY, s)) as AgentIdentity) : null;
  }
  private async token(id: AgentIdentity): Promise<string> {
    const st = this.ctx.storage;
    const t = (await st.get("token")) as { token: string; expiresAt: number } | undefined;
    if (t && t.expiresAt > Date.now()) return t.token;
    const n = await accessToken(id);
    await st.put("token", n);
    return n.token;
  }
  private async closeSession() {
    const st = this.ctx.storage, id = await this.identity();
    const s = (await st.get("session")) as Session | undefined;
    if (s && id) { try { await deleteSession(this.env.AGENT_ORG, Number(this.env.AGENT_POOL_ID), s.sessionId, await this.token(id)); } catch { /* ignore */ } }
    await st.delete("session");
  }

  async alarm() {
    const st = this.ctx.storage, org = this.env.AGENT_ORG, pool = Number(this.env.AGENT_POOL_ID);
    if (!(await st.get("running"))) return;
    let delay = 300; let stage = "init";
    try {
      const id = await this.identity();
      if (!id) return;
      stage = "token"; let token = await this.token(id);
      let s = (await st.get("session")) as Session | undefined;
      stage = "session"; if (!s) { s = await createSession(org, pool, id, token); await st.put("session", s); }
      await st.put("polls", (((await st.get("polls")) as number) || 0) + 1);
      stage = "poll"; const m = await nextMessage(org, pool, s, token, 28_000);
      stage = "message"; if (m) {
        if (m.messageType === "PipelineAgentJobRequest" || m.messageType === "JobRequest") {
          const body = await decryptBody(s, m);
          let j: any;
          try { j = JSON.parse(body); } catch (e: any) { throw new Error("body parse len=" + body.length + " c=" + [...body.slice(0, 3)].map((c) => c.charCodeAt(0)).join(",") + " type=" + String(m.messageType) + " keys=" + Object.keys(m).join(",") + " enc=" + String(!!s.aesKey)); }
          const requestId = Number(j.requestId);
          // Store (encrypted) first, so a failure later cannot lose the job; then free the slot at once.
          const a = this.env.ANCHORS.get(this.env.ANCHORS.idFromName("anchor:" + String(j.jobId)));
          await a.fetch("https://do/put", { method: "POST", body: JSON.stringify({ sealed: await seal(this.env.STORE_KEY, body), meta: { jobId: j.jobId, planId: j.plan?.planId, requestId, jobName: j.jobName, at: Date.now() } }) });
          await finishRequest(org, pool, requestId, token, "succeeded");
          if (this.env.AUTO_RUN === "1") {
            const k = this.env.ADMIN_KEY;
            await fetch(this.env.SELF_URL + "/admin/anchors/" + String(j.jobId), { method: "POST", headers: { Authorization: "Basic " + btoa(":" + k) }, body: JSON.stringify({ runner: "ubuntu", sibling: /_anchor$/.test(String(j.jobName)) }) });
          }
          await st.put("messages", (((await st.get("messages")) as number) || 0) + 1);
        }
        await deleteMessage(org, pool, s.sessionId, Number(m.messageId), token);
        delay = 0;
      }
      await st.delete("lastError");
    } catch (e: any) {
      const msg = "v3 " + stage + ": " + String(e?.message || e).slice(0, 60);
      await st.put("lastError", msg);
      const prev = ((await st.get("errors")) as string[]) || [];
      await st.put("errors", [...prev, msg].slice(-5));
      if (!/conflict/.test(msg)) { try { await this.closeSession(); } catch { /* ignore */ } }
      await st.delete("session"); await st.delete("token");
      delay = /conflict/.test(msg) ? 30_000 : 5_000;
    }
    if (await st.get("running")) await st.setAlarm(Date.now() + delay);
  }
}

/** One stored job message per anchor job: sealed, removed at hand-off or after 24 hours. */
export class AnchorDO extends DurableObject<ListenerEnv> {
  async fetch(req: Request): Promise<Response> {
    const path = new URL(req.url).pathname, st = this.ctx.storage;
    if (path === "/put") {
      const { sealed, meta } = JSON.parse(await req.text());
      await st.put({ sealed, meta });
      await st.setAlarm(Date.now() + UNCLAIMED_MS);
      return json({ ok: true });
    }
    if (path === "/meta") { const meta = await st.get("meta"); return meta ? json({ meta }) : json({ error: "none" }, 404); }
    if (path === "/take") {
      const sealed = (await st.get("sealed")) as string | undefined;
      if (!sealed) return json({ error: "none" }, 404);
      const message = await unseal(this.env.STORE_KEY, sealed);
      await st.deleteAll();
      return new Response(message, { headers: { "content-type": "application/json" } });
    }
    return json({ error: "not found" }, 404);
  }
  async alarm() { await this.ctx.storage.deleteAll(); }
}
