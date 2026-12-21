import type { } from "./ado.ts";
const json = (o: unknown, status = 200) => new Response(JSON.stringify(o), { status, headers: { "content-type": "application/json" } });

/** Hand a stored anchor message to a runner: reads the sibling job's record, creates the job like POST /jobs does. */
export async function runAnchor(env: any, jobId0: string, runner: string, keep = false): Promise<Response> {
        const r = await env.ANCHORS.get(env.ANCHORS.idFromName("anchor:" + jobId0)).fetch("https://do/peek", { method: "POST", body: "{}" });
        if (r.status !== 200) return json({ error: "no stored message" }, 404);
        const message: any = await r.json();
        const ep = (message.resources?.endpoints || []).find((e: any) => e.name === "SystemVssConnection");
        let jobId = message.jobId, identity: any = undefined;
        if (true) {
          // run under the sibling job X (identifier = this job's name without the _anchor suffix): read its record with the anchor's token
          const col = String(ep?.url || "").replace(/\/$/, "");
          const tl = await fetch(col + "/" + message.plan.scopeIdentifier + "/_apis/distributedtask/hubs/" + String(message.plan.planType || "Build").toLowerCase() + "/plans/" + message.plan.planId + "/timelines/" + message.timeline.id + "?includeRecords=true&api-version=7.1", { headers: { Authorization: "Bearer " + ep?.authorization?.parameters?.AccessToken } });
          if (!tl.ok) return json({ error: "timeline " + tl.status }, 502);
          const recs = ((await tl.json()) as any).records;
          const mine = recs.find((x: any) => x.id === message.jobId);
          const want = String(mine?.identifier || "").replace(/\.([^.]+)_anchor\./, ".$1.");
          const rec = recs.find((x: any) => x.type === "Job" && x.identifier === want);
          if (!rec) return json({ error: "no sibling record " + want }, 404);
          jobId = rec.id; identity = { jobId: rec.id, jobName: rec.identifier, jobDisplayName: rec.name };
        }
        const job = { identity, projectId: message.plan.scopeIdentifier, planId: message.plan.planId, jobId, timelineId: message.timeline.id, taskInstanceId: jobId,
          hubName: String(message.plan.planType || "Build").toLowerCase(), planUrl: String(ep?.url || "").replace(/\/$/, "") + "/", token: ep?.authorization?.parameters?.AccessToken, runner: runner, message };
        const id = [...crypto.getRandomValues(new Uint8Array(20))].map((x) => x.toString(16).padStart(2, "0")).join("");
        const c = await env.JOBS.get(env.JOBS.idFromName(id)).fetch("https://do/create", { method: "POST", body: JSON.stringify({ id, job }) });
        if (c.status === 200) await env.ANCHORS.get(env.ANCHORS.idFromName("anchor:" + jobId0)).fetch("https://do/take", { method: "POST", body: "{}" }); // hand-off done: delete the stored message
        return c.status === 200 ? json({ id }, 202) : json({ error: "create failed" }, 502);
}
