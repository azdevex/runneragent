# First slice results (project Proto, pipelines runneragent-test-1..7, branch runneragent-tests)

Worker: https://runneragent.ref12cf.workers.dev. Everything below was measured on 2026-12-20 unless marked *assumption*.
Runs: https://dev.azure.com/ref12/Proto/_build/results?buildId=<id>.

1. **Two dependent jobs, green** - build 39122 (First, then Second): both succeeded, steps (`say hello`, Bash step, CmdLine step)
   and logs visible under each job. Earlier runs 39119-39121 failed while the launcher was being fixed
   (404 from "//jobs"; worker variable names must be lower case).
2. **Failing step** - build 39123: step exit 3 -> job and run failed, the next step skipped, dependent job skipped.
3. **Cancel during a long step** - build 39124 (cancel PATCH at 06:36:19Z): ADO ended the waiting task at 06:36:34 (+15 s),
   the Worker's alarm told the runner to stop and the launcher saw it at 06:36:41 (+22 s), ADO closed the job and step as
   canceled at 06:36:51 (+32 s), the stock worker process exited at 06:37:18 (+59 s; exit 102, one minute cancel grace).
   Job result: canceled.
4. **Runner never calls in** - build 39125 (runner: ignore, workflow run skipped): dispatched 06:34:40, failed by the Worker
   at 06:38:39 (~4 min = the 240 s limit plus alarm step) with "No runner picked up the job within 4 minutes".
5. **10-minute printing step** - build 39126. **Not readable while running**: the step record had no log (`log: null`) and the
   build's log list had no log for it until the step ended (the step log, ids 6-8, was created 06:45:13, the step started 06:35:11).
   Only the live console feed existed. The stock worker uploads logs at step end. Needed: a log uploader that appends to
   the log in pieces (create log + record log reference at step start, POST appended lines) - the launcher would have to proxy/tap
   the worker's output, which the unmodified worker does not expose; this is the open item. (Live-feed view while running was not inspected visually.)
6. **Step kinds** - build 39127: `script`, `bash`, `pwsh` and `NodeTool@0` (plus node --version) all succeeded.
   Tried once, not supported: `checkout: self` (launcher rejects the step kind, job fails: build 39128 "Try");
   `$[ ]` in a script is delivered literally (bash tried to run it, step failed); a `condition: eq(variables['Build.Reason'],'Manual')`
   ran (build 39128 "Cond", first step succeeded). Output variables between jobs and matrix were *not tried* (template has no output plumbing / strategy).

## Created resources
Worker `runneragent` (+ Durable Object class JobDO, secrets SHARED_SECRET, GITHUB_DISPATCH_TOKEN); hexad secret RUNNERAGENT_SHARED_SECRET;
Proto: generic service connection `runneragent-coordinator` (authorized per pipeline), pipelines runneragent-test-1..7 (ids 113-119), branch `runneragent-tests`.
Cleaned: ref12labs/hexbox branch pseudo-agent-test and secret PSEUDO_AGENT_QUEUE_SAS deleted (HTTP 204). Proto pipelines 107-112, pool, queue untouched.
Runs 39119-39121 failed (setup), 39124 canceled by me; all other runs finished. Nothing is left running.

## GitHub Actions minutes
About 8 workflow runs with a job, roughly 8 min of wall time plus the 10-minute print job; billed (rounded up per job) about 20 min. Exact billing not queried.

## Not supported / next
checkout, output variables, `$[ ]`, matrix, container jobs, secrets handling beyond macro expansion, runners other than ubuntu, Windows launcher run (tests pass logic-wise; Linux pipes only).
Next: incremental log upload for long steps; checkout via a proper repository resource; use a GitHub App token for dispatch instead of the owner's token; tighten the stop grace.
Tests: worker `npm test` (19), launcher `dotnet test` (9); none skipped; run on Linux only here (Windows not run, paths use Path APIs).
