import { DurableObject } from "cloudflare:workers";
import { verifyOidc } from "./oidc.ts";
import { decideClaim, decideRunner, expectedRunName, timeoutReason } from "./handout.ts";
import { failJob, jobRecord, type Creds } from "./ado.ts";
import { registerAgent } from "./agent.ts";
export { AgentDO, AnchorDO } from "./listener.ts";

interface Env {
  JOBS: DurableObjectNamespace; SHARED_SECRET: string; GITHUB_DISPATCH_TOKEN: string;
  AGENTS: DurableObjectNamespace; ANCHORS: DurableObjectNamespace; STORE_KEY: string; ADMIN_KEY: string; AGENT_ORG: string; AGENT_POOL_ID: string;
  GITHUB_REPO: string; GITHUB_WORKFLOW: string; OIDC_AUDIENCE: string; NO_RUNNER_SECONDS: string; HEARTBEAT_TIMEOUT_SECONDS: string;
}
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const json = (o: unknown, status = 200) => new Response(JSON.stringify(o), { status, headers: { "content-type": "application/json" } });

function safeEqual(a: string, b: string) {
  const x = new TextEncoder().encode(a), y = new TextEncoder().encode(b);
  let d = x.length ^ y.length;
  for (let i = 0; i < Math.max(x.length, y.length); i++) d |= (x[i] ?? 0) ^ (y[i] ?? 0);
  return d === 0;
}
function basicPassword(req: Request): string {
  const h = req.headers.get("authorization") || "";
  if (!h.startsWith("Basic ")) return "";
  try { const s = atob(h.slice(6)); return s.slice(s.indexOf(":") + 1); } catch { return ""; }
}
let jwksCache: { at: number; keys: any } | null = null;
async function jwks() {
  if (jwksCache && Date.now() - jwksCache.at < 600_000) return jwksCache.keys;
  const r = await fetch("https://token.actions.githubusercontent.com/.well-known/jwks");
  if (!r.ok) throw new Error("jwks");
  jwksCache = { at: Date.now(), keys: await r.json() };
  return jwksCache.keys;
}
const gh = (env: Env) => ({ Authorization: "Bearer " + env.GITHUB_DISPATCH_TOKEN, Accept: "application/vnd.github+json", "User-Agent": "runneragent", "X-GitHub-Api-Version": "2022-11-28" });

export default {
  async fetch(req: Request, env: Env): Promise<Response> {
    const url = new URL(req.url);
    url.pathname = url.pathname.replace(/\/{2,}/g, "/");
    const parts = url.pathname.split("/").filter(Boolean);
    if (req.method === "GET" && parts.length === 0) return json({ service: "runneragent" });
    // Azure DevOps -> coordinator: create a job
    if (req.method === "POST" && url.pathname === "/jobs") {
      if (!safeEqual(basicPassword(req), env.SHARED_SECRET) || !env.SHARED_SECRET) return json({ error: "unauthorized" }, 401);
      let b: any;
      try { b = await req.json(); } catch { return json({ error: "bad json" }, 400); }
      for (const k of ["projectId", "planId", "jobId", "timelineId", "taskInstanceId"]) if (!UUID.test(String(b?.[k]))) return json({ error: "bad " + k }, 400);
      if (!/^https:\/\/dev\.azure\.com\/[A-Za-z0-9._-]+\/?$/.test(String(b.planUrl))) return json({ error: "bad planUrl" }, 400);
      if (!/^[a-z]+$/.test(String(b.hubName)) || typeof b.token !== "string" || !Array.isArray(b.steps)) return json({ error: "bad body" }, 400);
      const id = [...crypto.getRandomValues(new Uint8Array(20))].map((x) => x.toString(16).padStart(2, "0")).join("");
      const r = await env.JOBS.get(env.JOBS.idFromName(id)).fetch("https://do/create", { method: "POST", body: JSON.stringify({ id, job: b }) });
      return r.status === 200 ? json({ id }, 202) : json({ error: "create failed" }, 502);
    }
    // admin (shared secret): synthetic agents and stored anchor messages
    if (parts[0] === "admin") {
      if (!env.ADMIN_KEY || !safeEqual(basicPassword(req), env.ADMIN_KEY)) return json({ error: "unauthorized" }, 401);
      if (req.method === "POST" && parts[1] === "agents" && !parts[2]) {
        const b: any = await req.json().catch(() => ({}));
        const names: string[] = [];
        for (let i = Number(b.from ?? 1); i < Number(b.from ?? 1) + Number(b.count ?? 1); i++) {
          const name = "ra-slot-" + i;
          const identity = await registerAgent(env.AGENT_ORG, Number(env.AGENT_POOL_ID), name, String(b.pat));
          await env.AGENTS.get(env.AGENTS.idFromName(name)).fetch("https://do/init", { method: "POST", body: JSON.stringify({ identity }) });
          names.push(name);
        }
        return json({ registered: names });
      }
      if (req.method === "GET" && parts[1] === "agents" && parts[2]) return env.AGENTS.get(env.AGENTS.idFromName(parts[2])).fetch("https://do/status");
      if (req.method === "POST" && parts[1] === "agents" && parts[2] && parts[3] === "start") return env.AGENTS.get(env.AGENTS.idFromName(parts[2])).fetch("https://do/start");
      if (req.method === "POST" && parts[1] === "agents" && parts[2]) return env.AGENTS.get(env.AGENTS.idFromName(parts[2])).fetch("https://do/stop");
      if (req.method === "GET" && parts[1] === "anchors" && parts[2]) return env.ANCHORS.get(env.ANCHORS.idFromName("anchor:" + parts[2])).fetch("https://do/meta");
      if (req.method === "POST" && parts[1] === "anchors" && parts[2]) {
        // run a stored message on a runner: take it, build the hand-off, create the job as POST /jobs does
        const r = await env.ANCHORS.get(env.ANCHORS.idFromName("anchor:" + parts[2])).fetch("https://do/take", { method: "POST", body: "{}" });
        if (r.status !== 200) return json({ error: "no stored message" }, 404);
        const message: any = await r.json();
        const b: any = await req.json().catch(() => ({}));
        const ep = (message.resources?.endpoints || []).find((e: any) => e.name === "SystemVssConnection");
        let jobId = message.jobId, identity: any = undefined;
        if (b.sibling) {
          // run under the sibling job X (identifier = this job's name without the _anchor suffix): read its record with the anchor's token
          const col = String(ep?.url || "").replace(/\/$/, "");
          const tl = await fetch(col + "/" + message.plan.scopeIdentifier + "/_apis/distributedtask/hubs/" + String(message.plan.planType || "Build").toLowerCase() + "/plans/" + message.plan.planId + "/timelines/" + message.timeline.id + "?includeRecords=true&api-version=7.1", { headers: { Authorization: "Bearer " + ep?.authorization?.parameters?.AccessToken } });
          if (!tl.ok) return json({ error: "timeline " + tl.status }, 502);
          const want = String(message.jobName).replace(/_anchor$/, "");
          const rec = ((await tl.json()) as any).records.find((x: any) => x.type === "Job" && x.identifier === want);
          if (!rec) return json({ error: "no sibling record " + want }, 404);
          jobId = rec.id; identity = { jobId: rec.id, jobName: rec.identifier, jobDisplayName: rec.name };
        }
        const job = { identity, projectId: message.plan.scopeIdentifier, planId: message.plan.planId, jobId, timelineId: message.timeline.id, taskInstanceId: jobId,
          hubName: String(message.plan.planType || "Build").toLowerCase(), planUrl: String(ep?.url || "").replace(/\/$/, "") + "/", token: ep?.authorization?.parameters?.AccessToken, runner: b.runner || "ubuntu", message };
        const id = [...crypto.getRandomValues(new Uint8Array(20))].map((x) => x.toString(16).padStart(2, "0")).join("");
        const c = await env.JOBS.get(env.JOBS.idFromName(id)).fetch("https://do/create", { method: "POST", body: JSON.stringify({ id, job }) });
        return c.status === 200 ? json({ id }, 202) : json({ error: "create failed" }, 502);
      }
      return json({ error: "not found" }, 404);
    }
    // runner -> coordinator: /runner/<id>/(claim|heartbeat|done), GitHub OIDC bearer
    if (req.method === "POST" && parts[0] === "runner" && parts.length === 3 && /^[0-9a-f]{40}$/.test(parts[1])) {
      const m = /^Bearer (.+)$/.exec(req.headers.get("authorization") || "");
      if (!m) return json({ error: "unauthorized" }, 401);
      let claims: any;
      try {
        claims = await verifyOidc(m[1], await jwks(), { now: Math.floor(Date.now() / 1000), audience: env.OIDC_AUDIENCE, repository: env.GITHUB_REPO, workflow: env.GITHUB_WORKFLOW });
      } catch { return json({ error: "unauthorized" }, 401); }
      let run: any = undefined;
      if (parts[2] === "claim") {
        const r = await fetch("https://api.github.com/repos/" + env.GITHUB_REPO + "/actions/runs/" + encodeURIComponent(String(claims.run_id)), { headers: gh(env) });
        if (r.ok) { const x: any = await r.json(); run = { id: x.id, name: x.display_title, event: x.event, head_branch: x.head_branch, repository: x.repository, path: String(x.path || "").split("@")[0] }; }
      }
      const body = await req.text();
      return env.JOBS.get(env.JOBS.idFromName(parts[1])).fetch("https://do/" + parts[2], { method: "POST", body: JSON.stringify({ claims, run, body }) });
    }
    return json({ error: "not found" }, 404);
  },
};

export class JobDO extends DurableObject<Env> {
  async fetch(req: Request): Promise<Response> {
    const path = new URL(req.url).pathname;
    const env = this.env, st = this.ctx.storage;
    const input: any = JSON.parse(await req.text());
    if (path === "/create") {
      const { id, job } = input;
      const creds: Creds = { planUrl: job.planUrl, projectId: job.projectId, hubName: job.hubName, planId: job.planId, jobId: job.jobId, timelineId: job.timelineId, taskInstanceId: job.taskInstanceId, token: job.token };
      await st.put({ meta: { status: "waiting", opaqueId: id }, creds, job, createdAt: Date.now() });
      await st.setAlarm(Date.now() + 5000);
      const d = await fetch("https://api.github.com/repos/" + env.GITHUB_REPO + "/actions/workflows/" + env.GITHUB_WORKFLOW + "/dispatches", {
        method: "POST", headers: gh(env), body: JSON.stringify({ ref: "main", inputs: { id, runner: String(job.runner || "ubuntu") } }),
      });
      if (d.status !== 204) { await this.end("Could not start the GitHub workflow (HTTP " + d.status + ").", true); }
      return json({ ok: true });
    }
    const meta: any = await st.get("meta");
    if (path === "/claim") {
      const dec = decideClaim(meta, input.claims, input.run, env.GITHUB_REPO, env.GITHUB_WORKFLOW);
      if (!dec.ok) return json({ error: dec.reason }, dec.status);
      const job = await st.get("job");
      await st.delete("job");
      await st.put("meta", { ...meta, status: "claimed", runId: String(input.claims.run_id), lastBeat: Date.now() });
      return json({ job });
    }
    const dec = decideRunner(meta, input.claims);
    if (!dec.ok) return json({ error: dec.reason }, dec.status);
    if (path === "/heartbeat") {
      await st.put("meta", { ...meta, lastBeat: Date.now() });
      const stop: any = await st.get("stop");
      return json(stop ? { stop: true, reason: stop } : { stop: false });
    }
    if (path === "/done") {
      const creds: Creds = (await st.get("creds")) as Creds;
      const rec = meta.status === "ended" ? null : await jobRecord(creds);
      if (rec && rec.state !== "completed") await this.end("The runner finished without completing the job (exit code " + String(JSON.parse(input.body || "{}").exitCode ?? "?") + ").", true);
      else await this.end(null, false);
      return json({ ok: true });
    }
    return json({ error: "not found" }, 404);
  }

  /** Remove the stored job; optionally fail the Azure DevOps job first. Keeps a content-free tombstone for an hour. */
  async end(failMessage: string | null, fail: boolean) {
    const st = this.ctx.storage;
    const meta: any = await st.get("meta");
    const creds = (await st.get("creds")) as Creds | undefined;
    if (fail && failMessage && creds) await failJob(creds, failMessage);
    await st.deleteAll();
    await st.put("meta", { status: "ended", opaqueId: meta?.opaqueId });
    await st.setAlarm(Date.now() + 3600_000);
  }

  async alarm() {
    const st = this.ctx.storage, env = this.env;
    const meta: any = await st.get("meta");
    if (!meta) return;
    if (meta.status === "ended") { await st.deleteAll(); return; }
    const creds = (await st.get("creds")) as Creds;
    const createdAt = ((await st.get("createdAt")) as number) || Date.now();
    const now = Date.now();
    const rec = await jobRecord(creds);
    if (rec && rec.state === "completed") {
      if (meta.status === "waiting") { await this.end(null, false); return; }
      const stopAt = ((await st.get("stopAt")) as number) || now;
      if (!(await st.get("stop"))) { await st.put({ stop: rec.result === "canceled" ? "cancelled" : "completed", stopAt: now }); }
      if (now - stopAt > 60_000) { await this.end(null, false); return; }
      await st.setAlarm(now + 5000);
      return;
    }
    const why = timeoutReason(meta, now, Number(env.NO_RUNNER_SECONDS) * 1000, Number(env.HEARTBEAT_TIMEOUT_SECONDS) * 1000, createdAt);
    if (why) { await this.end(why, true); return; }
    await st.setAlarm(now + 5000);
  }
}
const _unused = expectedRunName;
