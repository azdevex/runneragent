import { test } from "node:test";
import assert from "node:assert/strict";
import { decideClaim, decideRunner, timeoutReason, expectedRunName } from "../src/handout.ts";

const repo = "azdevex/runneragent", wf = "run-job.yml";
const meta = { status: "waiting" as const, opaqueId: "abc" };
const claims = { run_id: "55", run_attempt: "1", repository: repo };
const run = { id: 55, name: expectedRunName("abc"), event: "workflow_dispatch", head_branch: "main", repository: { full_name: repo }, path: ".github/workflows/run-job.yml" };

test("claim succeeds for the dispatched run", () => assert.equal(decideClaim(meta, claims, run, repo, wf).ok, true));
test("claim is refused the second time", () => {
  const r: any = decideClaim({ ...meta, status: "claimed" }, claims, run, repo, wf);
  assert.equal(r.ok, false); assert.equal(r.status, 410);
});
test("claim refused for a run with a different title", () => assert.equal(decideClaim(meta, claims, { ...run, name: "runneragent other" }, repo, wf).ok, false));
test("claim refused when run id differs from the token's", () => assert.equal(decideClaim(meta, claims, { ...run, id: 56 }, repo, wf).ok, false));
test("claim refused for a push-triggered run", () => assert.equal(decideClaim(meta, claims, { ...run, event: "push" }, repo, wf).ok, false));
test("claim refused for re-run attempts", () => assert.equal(decideClaim(meta, { ...claims, run_attempt: "2" }, run, repo, wf).ok, false));
test("claim refused for unknown job and missing run", () => {
  assert.equal(decideClaim(undefined, claims, run, repo, wf).ok, false);
  assert.equal(decideClaim(meta, claims, undefined, repo, wf).ok, false);
});
test("only the claiming run may heartbeat", () => {
  const m = { status: "claimed" as const, opaqueId: "abc", runId: "55" };
  assert.equal(decideRunner(m, { run_id: 55 }).ok, true);
  assert.equal(decideRunner(m, { run_id: 56 }).ok, false);
  assert.equal(decideRunner(meta, { run_id: 55 }).ok, false);
});
test("timeouts: no runner and silent runner", () => {
  assert.match(timeoutReason({ status: "waiting", opaqueId: "a" }, 300_000, 240_000, 90_000, 0)!, /No runner/);
  assert.equal(timeoutReason({ status: "waiting", opaqueId: "a" }, 100_000, 240_000, 90_000, 0), null);
  assert.match(timeoutReason({ status: "claimed", opaqueId: "a", lastBeat: 0 }, 100_000, 240_000, 90_000, 0)!, /stopped reporting/);
});
