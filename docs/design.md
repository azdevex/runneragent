# runneragent design (as built)

```
Azure DevOps (server job, template pseudo-job.yml)
   | POST /jobs  (JSON, Basic auth: password = shared secret, from the generic service connection)
   v
Cloudflare Worker "runneragent"  -- one Durable Object per job (opaque id)
   | workflow_dispatch(id, runner) on azdevex/runneragent main
   v
GitHub Actions run "runneragent <id>"  (run-job.yml)
   | POST /runner/<id>/claim   (GitHub OIDC token, audience runneragent)  -> job handed out ONCE
   | POST /runner/<id>/heartbeat every 5 s -> {stop, reason}
   | POST /runner/<id>/done
   v
Launcher (C#, .NET 10) -> stock Agent.Worker (5.282.0, unmodified, spawnclient over two anonymous pipes)
   | step output, logs, records: straight to Azure DevOps with the job's own token
```

## Pieces
- **pipeline/pseudo-job.yml** emits a server job with one InvokeRESTAPI@1 task (generic service connection
  `runneragent-coordinator`: URL + shared secret as password; YAML holds no secret). Body is JSON: job ids,
  `$(system.AccessToken)`, job name/display name, runner, a few Build.* values, steps via `convertToJson`.
  `waitForCompletion: true`: the job ends when the stock worker completes the job record (or the Worker fails the task).
- **worker/** (TypeScript). `POST /jobs` needs the shared secret (constant-time compare). The Durable Object stores
  the job, dispatches the workflow with only the opaque id. Claim rules (`src/handout.ts`, `src/oidc.ts`): RS256 signature
  against GitHub's JWKS, issuer, audience, exp/nbf, repository, ref main, event workflow_dispatch, workflow_ref; the run
  named in the token must have title `runneragent <id>`, event workflow_dispatch, branch main, attempt 1. One claim only:
  the stored steps are deleted at claim. Heartbeat/done only from the claiming run.
  Alarm every 5 s reads the job record from Azure DevOps: if it is completed/cancelled the next heartbeat says stop;
  no claim within 240 s or no heartbeat for 90 s fails the task with an error message; at the end all stored data is deleted
  (a content-free tombstone lives one hour). Nothing is logged except nothing: no console output at all.
- **launcher/**: `TaskCatalog` (task id + highest exact version for name@major from `_apis/distributedtask/tasks`),
  `MessageBuilder` (PipelineAgentJobRequest with the original job id/name, variables, repository, endpoint), `AgentCache`
  (download of the release tarball if not cached; `.agent` settings), `WorkerHost` (starts the worker as the listener does,
  relays cancel as a CancelRequest frame, drops the worker's stdout/stderr unless the exit code is outside 100..104).
- **.github/workflows/run-job.yml**: gets the OIDC token, claims the job (masking token and OIDC jwt), runs the launcher.
  `runner: ignore` makes the job skip (used to test the no-runner timeout).

## Known limits
Steps are JSON from the server: `$(...)` macros are expanded by Azure DevOps at post time, so secret variables
referenced in steps reach the Worker (and its Durable Object). The job token lives in the Worker for the job's duration.
