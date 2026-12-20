using System.Text.Json.Nodes;

namespace RunnerAgent;

/// <summary>Builds the PipelineAgentJobRequest the stock Agent.Worker reads, from the delivered job.</summary>
public static class MessageBuilder
{
    public static JsonObject Build(JsonNode job, TaskCatalog catalog, string collectionId, Func<Guid>? newId = null, JsonNode? runRepositories = null)
    {
        newId ??= Guid.NewGuid;
        string S(string k) => job[k]?.GetValue<string>() ?? throw new InvalidOperationException("missing " + k);
        var col = S("planUrl").TrimEnd('/') + "/";
        var vars = job["vars"]?.AsObject() ?? new JsonObject();
        string V(string k, string d = "") => vars[k]?.GetValue<string>() ?? d;
        var token = S("token");
        var project = S("projectId");

        JsonObject Var(string v, bool secret = false) => new() { ["value"] = v, ["isSecret"] = secret };
        var variables = new JsonObject
        {
            ["system.culture"] = Var("en-US"),
            ["system.collectionuri"] = Var(col),
            ["system.collectionid"] = Var(collectionId),
            ["system.teamproject"] = Var(V("System.TeamProject", "Sample")),
            ["system.teamprojectid"] = Var(project),
            ["system.hosttype"] = Var(S("hubName")),
            ["system.planid"] = Var(S("planId")),
            ["system.jobid"] = Var(S("jobId")),
            ["system.timelineid"] = Var(S("timelineId")),
            ["system.taskinstanceid"] = Var(S("taskInstanceId")),
            ["system.accesstoken"] = Var(token, true),
            ["system.debug"] = Var("false"),
            // "Hosted" is what the artifact tasks and the git provider require; the worker then takes task downloads from these two URLs.
            ["system.servertype"] = Var("Hosted"),
            ["system.taskdefinitionsuri"] = Var(col),
            ["system.teamfoundationcollectionuri"] = Var(col),
        };
        foreach (var (k, v) in vars)
        {
            var key = k.ToLowerInvariant();
            if (v is not null && !variables.ContainsKey(key)) variables[key] = Var(v.GetValue<string>());
        }

        // Author-declared variables: "vars" (plain) and "secrets" (isSecret: masked by the stock worker, reach a step only via env/macro mapping).
        // A value still of the form $(name) means Azure DevOps had no such variable: it is dropped, not delivered.
        AddUser(job["userVars"], false);
        AddUser(job["secretVars"], true);
        void AddUser(JsonNode? src, bool secret)
        {
            foreach (var (k, v) in src?.AsObject() ?? new JsonObject())
            {
                var val = v?.ToString() ?? "";
                if (val == "$(" + k + ")" || val.StartsWith("$[")) continue;
                variables[k.ToLowerInvariant()] = Var(val, secret);
            }
        }

        var repoId = V("Build.Repository.ID");
        var repoName = V("Build.Repository.Name");
        var repoUrl = V("Build.Repository.Uri");
        var repoRef = V("Build.SourceBranch");
        const string endpointId = "00000000-0000-4000-8000-000000000001";
        var repo = new JsonObject
        {
            ["endpoint"] = new JsonObject { ["id"] = endpointId, ["name"] = "SystemVssConnection" },
            ["alias"] = "self", ["id"] = repoId, ["type"] = "git", ["url"] = repoUrl, ["version"] = V("Build.SourceVersion"),
            ["properties"] = new JsonObject
            {
                ["id"] = repoId, ["name"] = repoName, ["fullName"] = repoName, ["ref"] = repoRef, ["type"] = "git",
                ["url"] = repoUrl, ["path"] = "s", ["clean"] = "false", ["self"] = "true", ["artifactName"] = "self",
            },
        };

        // Other repository resources: values come from the run's resources (alias -> repository id, full name, ref, version), as Azure DevOps reports them.
        var repos = new JsonArray(repo);
        foreach (var alias in CheckoutAliases(job).Where(a => a != "self"))
        {
            var rr = runRepositories?[alias] ?? throw new NotSupportedException("checkout of '" + alias + "': the run has no repository resource with that alias");
            var full = rr["repository"]?["fullName"]?.GetValue<string>() ?? "";
            var slash = full.IndexOf('/');
            var rProject = slash > 0 ? full[..slash] : V("System.TeamProject");
            var rName = slash > 0 ? full[(slash + 1)..] : full;
            var rId = rr["repository"]?["id"]?.GetValue<string>() ?? "";
            var rRef = rr["refName"]?.GetValue<string>() ?? "";
            var rUrl = col + Uri.EscapeDataString(rProject) + "/_git/" + Uri.EscapeDataString(rName);
            repos.Add(new JsonObject
            {
                ["endpoint"] = new JsonObject { ["id"] = endpointId, ["name"] = "SystemVssConnection" },
                ["alias"] = alias, ["id"] = rId, ["type"] = "git", ["url"] = rUrl, ["version"] = rr["version"]?.GetValue<string>() ?? "",
                ["properties"] = new JsonObject
                {
                    ["id"] = rId, ["name"] = rName, ["fullName"] = full, ["ref"] = rRef, ["type"] = "git", ["url"] = rUrl, ["project"] = rProject,
                },
            });
        }

        var steps = new JsonArray();
        var n = 0;
        foreach (var s in job["steps"]?.AsArray() ?? new JsonArray()) steps.Add(BuildStep(s!, catalog, newId, ++n));

        return new JsonObject
        {
            ["messageType"] = "PipelineAgentJobRequest",
            ["plan"] = new JsonObject { ["scopeIdentifier"] = project, ["planType"] = "Build", ["version"] = 12, ["planId"] = S("planId"), ["planGroup"] = S("planId") },
            ["timeline"] = new JsonObject { ["id"] = S("timelineId"), ["changeId"] = 1 },
            ["jobId"] = S("jobId"),
            ["jobDisplayName"] = job["displayName"]?.GetValue<string>() ?? S("jobName"),
            ["jobName"] = S("jobName"),
            ["requestId"] = 1,
            ["lockedUntil"] = "2099-01-01T00:00:00Z",
            ["resources"] = new JsonObject
            {
                ["endpoints"] = new JsonArray(new JsonObject
                {
                    ["id"] = endpointId, ["type"] = "Generic", ["data"] = new JsonObject(), ["name"] = "SystemVssConnection", ["url"] = col,
                    ["authorization"] = new JsonObject { ["parameters"] = new JsonObject { ["AccessToken"] = token }, ["scheme"] = "OAuth" },
                }),
                ["repositories"] = repos,
            },
            ["workspace"] = new JsonObject { ["clean"] = null },
            ["variables"] = variables,
            ["steps"] = steps,
            ["contextData"] = new JsonObject(),
        };
    }

    public const string CheckoutTaskId = "6d15af64-176c-496d-b583-fd2ae21d4df4";

    /// <summary>Aliases of the checkout steps in the job, in order (the plain and the compiled task form).</summary>
    public static IEnumerable<string> CheckoutAliases(JsonNode job)
    {
        foreach (var s in job["steps"]?.AsArray() ?? new JsonArray())
        {
            if (s?["checkout"] is not null) yield return s["checkout"]!.ToString();
            else if (s?["task"]?.GetValue<string>() is { } t && t.StartsWith(CheckoutTaskId, StringComparison.OrdinalIgnoreCase))
                yield return s["inputs"]?["repository"]?.ToString() ?? "self";
        }
    }

    static JsonObject BuildCheckout(JsonNode s, JsonNode src, string repo, Func<Guid> newId, int n)
    {
        if (repo != "self") throw new NotSupportedException("checkout of '" + repo + "' needs a repository resource, which is not supported in this slice (only 'self')");
        var inputs = new JsonObject { ["repository"] = "self" };
        foreach (var k in new[] { "clean", "fetchDepth", "fetchTags", "lfs", "submodules", "persistCredentials", "path", "fetchFilter" })
            if (src[k] is not null) inputs[k] = src[k]!.ToString().ToLowerInvariant() is var l && (l == "true" || l == "false") ? l : src[k]!.ToString();
        return new JsonObject
        {
            ["type"] = "task",
            ["reference"] = new JsonObject { ["id"] = CheckoutTaskId, ["name"] = "Checkout", ["version"] = "1.0.0" },
            ["id"] = newId().ToString(),
            ["name"] = s["name"]?.GetValue<string>() ?? "step" + n,
            ["displayName"] = s["displayName"]?.GetValue<string>() ?? "Checkout",
            ["enabled"] = true,
            ["condition"] = s["condition"]?.GetValue<string>() ?? "succeeded()",
            ["continueOnError"] = false,
            ["timeoutInMinutes"] = 0,
            ["inputs"] = inputs,
            ["environment"] = new JsonObject(),
        };
    }

    static JsonObject BuildStep(JsonNode s, TaskCatalog catalog, Func<Guid> newId, int n)
    {
        if (s["checkout"] is not null) return BuildCheckout(s, s, s["checkout"]!.ToString(), newId, n);
        var task = s["task"]?.GetValue<string>();
        // Azure DevOps compiles "- checkout: self" in a template to the task 6d15af64-...@1 with the checkout options as inputs.
        if (task is not null && task.StartsWith(CheckoutTaskId, StringComparison.OrdinalIgnoreCase))
            return BuildCheckout(s, s["inputs"] ?? new JsonObject(), s["inputs"]?["repository"]?.ToString() ?? "self", newId, n);
        if (task is null)
        {
            var kind = (s as JsonObject)?.Select(p => p.Key).FirstOrDefault() ?? "?";
            throw new NotSupportedException($"step kind '{kind}' is not supported in this slice");
        }
        var r = catalog.Resolve(task);
        var inputs = new JsonObject();
        foreach (var (k, v) in s["inputs"]?.AsObject() ?? new JsonObject()) inputs[catalog.InputName(r.Id, k)] = v?.ToString() ?? "";
        var env = new JsonObject();
        foreach (var (k, v) in s["env"]?.AsObject() ?? new JsonObject()) env[k] = v?.ToString() ?? "";
        var step = new JsonObject
        {
            ["type"] = "task",
            ["reference"] = new JsonObject { ["id"] = r.Id, ["name"] = r.Name, ["version"] = r.Version },
            ["id"] = newId().ToString(),
            ["name"] = s["name"]?.GetValue<string>() ?? "step" + n,
            ["displayName"] = s["displayName"]?.GetValue<string>() ?? r.Name + " step",
            ["enabled"] = !string.Equals(s["enabled"]?.ToString(), "false", StringComparison.OrdinalIgnoreCase),
            ["condition"] = s["condition"]?.GetValue<string>() ?? "succeeded()",
            ["continueOnError"] = string.Equals(s["continueOnError"]?.ToString(), "true", StringComparison.OrdinalIgnoreCase),
            ["timeoutInMinutes"] = int.TryParse(s["timeoutInMinutes"]?.ToString(), out var t) ? t : 0,
            ["inputs"] = inputs,
            ["environment"] = env,
        };
        return step;
    }
}
