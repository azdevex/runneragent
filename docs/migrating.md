# Moving a pipeline to runneragent

Put `pipeline/pseudo-job.yml` in your repository and create a generic service connection named `runneragent-coordinator`
(URL of the coordinator, password = shared secret). Authorize it for the pipeline.

## Before
```yaml
jobs:
- job: Build
  pool:
    vmImage: ubuntu-latest
  variables:
    config: Release
  steps:
  - checkout: self
  - script: dotnet build -c $(config)
  - script: dotnet publish -o out
    env:
      API_KEY: $(apiKey)
  - publish: out
    artifact: drop
```

## After
```yaml
jobs:
- template: pseudo-job.yml
  parameters:
    name: Build
    runner: ubuntu            # or windows
    variables:                # was: job-level variables
      config: Release
    secrets:                  # secret variables the steps use
      apiKey: $(apiKey)
    steps:                    # unchanged
    - checkout: self
    - script: dotnet build -c $(config)
    - script: dotnet publish -o out
      env:
        API_KEY: $(apiKey)
    - publish: out
      artifact: drop
```

Changes an author makes:
1. Replace `job:` + `pool:` with `- template: pseudo-job.yml` and `parameters:`; `job` becomes `name`, `displayName` stays `displayName`.
2. `pool.vmImage` becomes `runner: ubuntu` or `runner: windows`.
3. Job `variables:` move to the `variables` parameter; secret ones used by steps also go in `secrets`.
4. `dependsOn`, `timeoutInMinutes` are parameters with the same meaning. Other job-level variables read by the server job go in `jobVariables`.
5. Steps go under `steps` unchanged. Output variables (`isOutput=true`) work as before; read them from a dependent job as usual.
6. Nothing else in the pipeline changes (stages, triggers, other jobs on other pools).

## Not supported
- `strategy` (matrix, parallel), container jobs, service containers, `resources` repositories of type GitHub; use `git clone` for public repositories.
- `$[ ]` runtime expressions inside steps; `condition:` and `$(var)` work.
- Runners other than `ubuntu` and `windows`; job-level `condition` and `continueOnError` on the template are not parameters.
- Live step logs through the API while the step runs (same as a Microsoft-hosted agent).

## Job options
`condition`, `continueOnError` and `strategy` (matrix) are template parameters with their normal meaning. `$[ ]` works in `jobVariables` (a `variables:` mapping) and `condition`, not inside scripts.

## Checking out other Azure DevOps repositories
Declare the repository under `resources.repositories` and add `- checkout: <alias>` to the steps. Add `uses: repositories: [<alias>]` to the server job (the template can take it as a parameter): without it Azure DevOps does not authorize the job token for the other repository and the fetch fails with TF401019. No keys are needed. Azure DevOps asks for a one-time permit of the repository resource for each pipeline (and of the coordinator service connection for a new pipeline), as for any agent pipeline. A repository in another project is refused (TF401019) while the pipeline's project has 'Limit job authorization scope to current project for non-release pipelines' on; turning that project setting off, or granting the pipeline's project build service identity read access in the other project, is what allows it. With the Git 'Contribute' permission on the other repository, `persistCredentials: true` lets a script push to an existing branch; creating a branch also needs 'Create branch'.
