// Rules for handing a job out. Pure, so they can be tested without a Worker runtime.
export interface Meta { status: "waiting" | "claimed" | "ended"; opaqueId: string; runId?: string; lastBeat?: number }
export interface RunInfo { id: number | string; name: string; event: string; head_branch: string; repository?: { full_name: string }; path?: string }
export type Decision = { ok: true } | { ok: false; status: number; reason: string };

export function expectedRunName(opaqueId: string) { return "runneragent " + opaqueId; }

/** One claim only, by the run that was dispatched for this opaque id. */
export function decideClaim(meta: Meta | undefined, claims: { run_id: string | number; run_attempt?: string | number; repository: string }, run: RunInfo | undefined, repo: string, workflow: string): Decision {
  if (!meta) return { ok: false, status: 404, reason: "unknown job" };
  if (meta.status !== "waiting") return { ok: false, status: 410, reason: "already handed out or ended" };
  if (!run) return { ok: false, status: 403, reason: "run not found" };
  if (String(run.id) !== String(claims.run_id)) return { ok: false, status: 403, reason: "run mismatch" };
  if (run.name !== expectedRunName(meta.opaqueId)) return { ok: false, status: 403, reason: "run was not dispatched for this job" };
  if (run.event !== "workflow_dispatch" || run.head_branch !== "main") return { ok: false, status: 403, reason: "wrong run kind" };
  if (run.repository && run.repository.full_name !== repo) return { ok: false, status: 403, reason: "wrong repository" };
  if (run.path && run.path !== ".github/workflows/" + workflow) return { ok: false, status: 403, reason: "wrong workflow" };
  if (String(claims.run_attempt ?? "1") !== "1") return { ok: false, status: 403, reason: "re-run not allowed" };
  return { ok: true };
}

/** Later calls (heartbeat, done) only from the run that claimed. */
export function decideRunner(meta: Meta | undefined, claims: { run_id: string | number }): Decision {
  if (!meta) return { ok: false, status: 404, reason: "unknown job" };
  if (meta.status === "waiting") return { ok: false, status: 409, reason: "not claimed" };
  if (meta.runId !== String(claims.run_id)) return { ok: false, status: 403, reason: "not the claiming run" };
  return { ok: true };
}

export function timeoutReason(meta: Meta, now: number, noRunnerMs: number, beatMs: number, createdAt: number): string | null {
  if (meta.status === "waiting" && now - createdAt > noRunnerMs) return "No runner picked up the job within " + Math.round(noRunnerMs / 60000 * 10) / 10 + " minutes (runneragent coordinator).";
  if (meta.status === "claimed" && now - (meta.lastBeat ?? createdAt) > beatMs) return "The runner stopped reporting for " + Math.round(beatMs / 1000) + " seconds (runneragent coordinator).";
  return null;
}
