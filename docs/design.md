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

## Runner details and logs
- The launcher appends the runner details (workflow run link, runner name, OS and image, CPUs, memory, free disk, Azure region) to the job's own top-level log, best effort; there is no separate step. The region comes from the instance metadata address with a 4 s timeout; any failure prints "unknown" and never fails the job. The job record's worker name is the runner name.
- Step logs are written by the stock worker exactly as on a Microsoft-hosted agent: uploaded when the step ends (or when an 8 MiB page fills).
  The launcher adds nothing to this. Launcher output on GitHub is limited to status lines.
- Step conditions are evaluated by the stock worker. `$[ ]` is a compile-time/server feature and is not evaluated in scripts.

## Known limits
Steps are JSON from the server: `$(...)` macros are expanded by Azure DevOps at post time, so secret variables
referenced in steps reach the Worker (and its Durable Object). The job token lives in the Worker for the job's duration.

## Startup (third slice)
The workflow restores the published launcher and the stock agent from one cache keyed by commit, agent version and OS. Checkout and the launcher build run only on a cache miss, so a repeat run spends about 2 s on restore (Ubuntu) or 7 s (Windows) before the worker starts; a miss still costs the old 12-18 s.

## Job-level options
The template takes `condition` (string), `continueOnError` (boolean) and `strategy` (object). They are put on the server job itself, so Azure DevOps evaluates them: a job whose condition is false is skipped without a runner, a failed job with `continueOnError: true` makes the run partially succeeded, and `strategy: matrix` is expanded by Azure DevOps into one server job per leg (each hands its steps to a runner; the leg's variables are available as `$(name)` in steps). `jobVariables` values written as `$[ ... ]` are evaluated by Azure DevOps. Inside a script `$[ ]` is not evaluated (as on a normal agent).

## Scale
12 and 30 independent jobs (half Ubuntu, half Windows) all ran green. Azure DevOps starts server jobs over about a minute for 30; GitHub started every run without queueing. No throttling or refusal was seen.

The runner details are appended to the log of the job node itself (after the worker finishes, ending with a closing line so the last value is not lost) as well as to the parent record's log.

## Other repositories
A server job gets only the checkout alias in its steps: the `$(resources.repositories.<alias>.*)` macros are not expanded in a server job's request body and compile-time `resources` is not visible in the template. The launcher therefore reads the run with the job token (GET `_apis/pipelines/{definition}/runs/{build}`), whose `resources.repositories` lists each alias with repository id, full name (project/name), ref and version. For each non-self checkout alias it adds a repository entry to the job message (same endpoint as self, url built from the collection, project and name, ref and version as reported) and keeps the alias in the Checkout task's `repository` input. The worker does the git work with the same job token, so no per-repository code or keys exist. The server job must declare `uses: repositories:`; that is what scopes the token to the other repository.

Azure DevOps decides the rest: the one-time permit of the repository resource per pipeline, the job token scope (the server job's `uses: repositories:`), the project's job authorization scope for other projects, and Git permissions for pushing. The launcher and worker add no checks of their own.

## Status: parked
Work on the anchor designs is paused. The code and the deployed coordinator stay in place; the listener loop is stopped.

What works:
- Server-job path, end to end (this document): a server job hands its steps to a runner, the stock worker runs them, the server job completes.
- Anchor plus server-job pair: an agent job on a dedicated pool carries the real job message; a coordinator-side listener takes and releases it at once; the paired server job's runner runs the stored message.
- Two-agent pair: the anchor message runs on a runner under the identity of a second agent job left pending on an offline placeholder pool. The anchor's own job token was enough to write that job's timeline, logs and the worker's job-completed event, and downstream jobs waited for it.
- Coordinator listener: synthetic agents registered once, session, long poll, message decryption, delete and finish of the request at once, message kept encrypted until claimed.

Open questions:
- Outputs through a duplicate agent job (the job-completed event has no outputs; step-record output variables were not seen by a dependent job) and secret outputs.
- Failure, cancel and rerun on the two-agent pair.
- Whether a long-pending job hits a timeout, and how many parallel slots it holds.

