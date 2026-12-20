// Azure DevOps calls made with the job's own token. Messages never contain the token or steps.
export interface Creds { planUrl: string; projectId: string; hubName: string; planId: string; jobId: string; timelineId: string; taskInstanceId: string; token: string }

const root = (c: Creds) => c.planUrl.replace(/\/$/, "") + "/" + c.projectId + "/_apis/distributedtask/hubs/" + c.hubName + "/plans/" + c.planId;
const hdr = (c: Creds) => ({ Authorization: "Bearer " + c.token, "Content-Type": "application/json" });

/** State of the job record: null when it cannot be read. */
export async function jobRecord(c: Creds): Promise<{ state: string; result: string | null } | null> {
  try {
    const r = await fetch(root(c) + "/timelines/" + c.timelineId + "?includeRecords=true&api-version=7.1", { headers: hdr(c) });
    if (r.status === 401 || r.status === 403) return { state: "completed", result: "canceled" };
    if (!r.ok) return null;
    const t: any = await r.json();
    const rec = (t.records || []).find((x: any) => x.id === c.jobId);
    return rec ? { state: rec.state, result: rec.result ?? null } : null;
  } catch { return null; }
}

/** Fail the waiting server task with a visible error message. */
export async function failJob(c: Creds, message: string): Promise<number> {
  try {
    await fetch(root(c) + "/timelines/" + c.timelineId + "/records?api-version=7.1", {
      method: "PATCH", headers: hdr(c),
      body: JSON.stringify({ count: 1, value: [{ id: c.taskInstanceId, issues: [{ type: "error", message }] }] }),
    });
  } catch { /* best effort */ }
  try {
    const r = await fetch(root(c) + "/events?api-version=7.1", {
      method: "POST", headers: hdr(c),
      body: JSON.stringify({ name: "TaskCompleted", taskId: c.taskInstanceId, jobId: c.jobId, result: "failed" }),
    });
    return r.status;
  } catch { return 0; }
}
