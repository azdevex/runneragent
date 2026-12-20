# Status and limits

What works (checked on Ubuntu and Windows runners):
- A server job from the template hands its steps to the coordinator; the unmodified Azure Pipelines worker runs them on a GitHub Actions runner and reports straight to Azure DevOps (steps, logs, timeline, results).
- Step kinds: `script`, `bash`, `pwsh`, tasks by `name@major`, and `checkout: self` and `checkout: <alias>` of an Azure DevOps Git repository resource.
- Variables, mapped secrets, output variables between jobs, artifact publish/download, `dependsOn`, step conditions (`succeeded()`, `failed()`, `always()`, comparisons on `variables[...]`).
- Failure (later steps skip, dependents skip) and cancellation (the job ends canceled, the worker stops within about a minute).
- A first "Runner" step prints the workflow run, runner name, OS and image, CPUs, memory, free disk and Azure region (or "unknown"). The same lines go to the job's own log.

What does not work or differs:
- `$[ ]` runtime expressions inside a script are not evaluated (the text reaches the script as it is). `$(var)` macros are expanded by Azure DevOps.
- Repository resources of type GitHub are not supported; use plain `git clone` in a script for public repositories. Azure DevOps Git repository resources are supported (see design.md, Other repositories).
- No matrix or `strategy` in the template, no container jobs, no runner pools other than the labels the workflow knows.
- Secrets referenced as `$(name)` in steps are expanded by Azure DevOps and so pass through the coordinator for the job's duration.
- Logs of a step are not readable through the logs API while the step runs; they appear when the step ends. This is what the stock worker does on a Microsoft-hosted agent too (it uploads a log when the step ends or an 8 MiB page fills); the live console uses a separate feed.
- Startup takes roughly half a minute (workflow dispatch plus runner start).

Details of the design are in design.md; how to move a pipeline over is in migrating.md.

Third slice: faster startup from a commit-keyed cache, 12 and 30 job runs, job-level condition, continueOnError and matrix strategy.
