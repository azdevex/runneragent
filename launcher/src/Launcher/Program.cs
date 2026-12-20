using System.Diagnostics;
using System.Text.Json.Nodes;
using RunnerAgent;

// usage: Launcher <job.json>   (env: COORDINATOR, JOB_ID, AGENT_VERSION, CACHE_DIR). Prints no step output, token or step content.
var jobPath = args.Length > 0 ? args[0] : throw new ArgumentException("job file");
var coordinatorUrl = Environment.GetEnvironmentVariable("COORDINATOR") ?? throw new InvalidOperationException("COORDINATOR");
var opaqueId = Environment.GetEnvironmentVariable("JOB_ID") ?? throw new InvalidOperationException("JOB_ID");
var version = Environment.GetEnvironmentVariable("AGENT_VERSION") ?? AgentCache.DefaultVersion;
var cacheDir = Environment.GetEnvironmentVariable("CACHE_DIR") ?? Path.Combine(Path.GetTempPath(), "runneragent-cache");
Directory.CreateDirectory(cacheDir);

var job = JsonNode.Parse(File.ReadAllText(jobPath))!["job"]!;
File.Delete(jobPath);
Console.WriteLine("::add-mask::" + job["token"]!.GetValue<string>());

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
var coordinator = new Coordinator(http, coordinatorUrl, opaqueId);
var sw = Stopwatch.StartNew();
var stopped = false;
async Task<int> Fail(string why) { Console.WriteLine("launcher: " + why); try { await coordinator.PostAsync("done", new JsonObject { ["exitCode"] = -1 }); } catch { } return 1; }

try
{
    var col = job["planUrl"]!.GetValue<string>().TrimEnd('/') + "/";
    var token = job["token"]!.GetValue<string>();
    JsonObject? stored = job["message"] as JsonObject; // a message stored by the coordinator (anchor path)
    JsonObject message;
    if (stored != null)
    {
        message = (JsonObject)(job["identity"] != null ? (IIdentitySwap)new SiblingIdentity() : new KeepIdentity()).Apply(stored, job); // identity decided later: swap this class
        Console.WriteLine("launcher: running a stored message");
    }
    else
    {
    var catalog = await TaskCatalog.FetchAsync(http, col, token);
    string collectionId;
    using (var req = new HttpRequestMessage(HttpMethod.Get, col + "_apis/connectionData"))
    {
        req.Headers.Authorization = new("Bearer", token);
        using var res = await http.SendAsync(req);
        collectionId = JsonNode.Parse(await res.Content.ReadAsStringAsync())?["instanceId"]?.GetValue<string>() ?? Guid.Empty.ToString();
    }
    JsonNode? runRepositories = null;
    if (MessageBuilder.CheckoutAliases(job).Any(a => a != "self"))
    {
        // The job token reads the run's own resources: alias -> repository id, full name, ref, version.
        var v = job["vars"]!;
        using var rq = new HttpRequestMessage(HttpMethod.Get, col + job["projectId"]!.GetValue<string>() + "/_apis/pipelines/" + v["System.DefinitionId"] + "/runs/" + v["Build.BuildId"] + "?api-version=7.1");
        rq.Headers.Authorization = new("Bearer", token);
        using var rs = await http.SendAsync(rq);
        var body = await rs.Content.ReadAsStringAsync();
        if (!rs.IsSuccessStatusCode) return await Fail("unsupported: reading the run's repository resources failed with HTTP " + (int)rs.StatusCode);
        runRepositories = JsonNode.Parse(body)?["resources"]?["repositories"];
        Console.WriteLine("launcher: run resources listed " + (runRepositories is JsonObject ro ? string.Join(",", ro.Select(x => x.Key)) : "no repositories") + " (HTTP " + (int)rs.StatusCode + ")");
    }
    try { message = MessageBuilder.Build(job, catalog, collectionId, null, runRepositories); }
    catch (NotSupportedException e) { return await Fail("unsupported: " + e.Message); }
    }
    var agentDir = await AgentCache.EnsureAsync(http, cacheDir, version);
    AgentCache.WriteSettings(agentDir, col.TrimEnd('/'), Environment.GetEnvironmentVariable("RUNNER_NAME"));
    var info = "";
    try
    {
        // Runner details in the job's top-level log only. Never fails the job.
        var msw = System.Diagnostics.Stopwatch.StartNew();
        info = RunnerInfo.Collect(http, cacheDir);
        Console.WriteLine($"launcher: runner details collected in {msw.ElapsedMilliseconds} ms");
        var top = await TopLog.AppendAsync(http, col, job["projectId"]!.GetValue<string>(), job["hubName"]!.GetValue<string>(), job["planId"]!.GetValue<string>(), job["timelineId"]!.GetValue<string>(), job["jobId"]!.GetValue<string>(), token, "runneragent runner details:\n" + info.TrimEnd() + "\nend of runner details\n");
        Console.WriteLine("launcher: job log " + (top ? "accepted" : "did not accept") + " the runner details");
    }
    catch { }
    Console.WriteLine($"launcher: ready after {sw.Elapsed.TotalSeconds:F1}s, starting stock Agent.Worker {version}");

    var host = new WorkerHost();
    using var cts = new CancellationTokenSource();
    var beat = Task.Run(async () =>
    {
        while (!cts.IsCancellationRequested)
        {
            try
            {
                var r = await coordinator.PostAsync("heartbeat");
                if (r?["stop"]?.GetValue<bool>() == true && !stopped)
                {
                    stopped = true;
                    Console.WriteLine("launcher: coordinator says stop (" + r["reason"] + "), cancelling the worker");
                    await host.CancelAsync();
                    _ = Task.Delay(TimeSpan.FromSeconds(75)).ContinueWith(_ => Environment.Exit(3)); // hard stop if the worker ignores the cancel
                }
            }
            catch (Exception e) { Console.WriteLine("launcher: heartbeat failed: " + e.Message); }
            try { await Task.Delay(5000, cts.Token); } catch (OperationCanceledException) { }
        }
    });
    var code = await host.RunAsync(agentDir, message.ToJsonString(), job["jobId"]!.GetValue<string>());
    cts.Cancel();
    try
    {
        // The job node's own log belongs to the stock worker and is complete now: append the runner details to it too.
        var again = await TopLog.AppendAsync(http, col, job["projectId"]!.GetValue<string>(), job["hubName"]!.GetValue<string>(), job["planId"]!.GetValue<string>(), job["timelineId"]!.GetValue<string>(), job["jobId"]!.GetValue<string>(), token, "\nrunneragent runner details:\n" + info.TrimEnd() + "\nend of runner details\n", 5000, true);
        Console.WriteLine("launcher: job node log " + (again ? "accepted" : "did not accept") + " the runner details");
    }
    catch { }
    Console.WriteLine($"launcher: worker exit code {code} after {sw.Elapsed.TotalSeconds:F1}s");
    await coordinator.PostAsync("done", new JsonObject { ["exitCode"] = code });
    return code is >= 100 and <= 104 ? 0 : 1;
}
catch (Exception e)
{
    return await Fail(e.GetType().Name + ": " + e.Message.Replace(job["token"]!.GetValue<string>(), "***"));
}
