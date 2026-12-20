using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace RunnerAgent;

/// <summary>
/// Makes a long, quiet step readable while it runs. The stock worker keeps a step's log on disk (_diag/pages, already masked) and uploads it
/// when the step ends or an 8 MB page fills. This tails that page file and appends it to a log the step record points at, in pieces.
/// When the step ends the stock worker attaches its own complete log to the record and ours is superseded. Output goes only to Azure DevOps.
/// Best effort: any failure is swallowed.
/// </summary>
public class LiveLog(HttpClient http, string collectionUri, string projectId, string hubName, string planId, string timelineId, string jobId, string token, string agentDir)
{
    readonly Dictionary<string, string> _claimed = new(); // record id -> page file
    readonly Dictionary<string, long> _offset = new();     // record id -> bytes sent
    readonly Dictionary<string, int> _logIds = new();      // record id -> log id
    readonly HashSet<string> _doneFiles = new();
    string Root => collectionUri.TrimEnd('/') + "/" + projectId + "/_apis/distributedtask/hubs/" + hubName + "/plans/" + planId;

    async Task<JsonNode?> SendAsync(HttpMethod m, string url, HttpContent? c = null)
    {
        using var req = new HttpRequestMessage(m, url) { Content = c };
        req.Headers.Authorization = new("Bearer", token);
        using var res = await http.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode) return null;
        return text.Length > 0 && text[0] == '{' ? JsonNode.Parse(text) : new JsonObject();
    }

    static string? FirstTimestamp(string file)
    {
        try
        {
            using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(f);
            var l = r.ReadLine();
            return l is { Length: > 28 } ? l[..28] : null;
        }
        catch { return null; }
    }

    public async Task RunAsync(CancellationToken ct, int intervalMs = 6000)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(); } catch { }
            try { await Task.Delay(intervalMs, ct); } catch (OperationCanceledException) { }
        }
    }

    public async Task TickAsync()
    {
        var tl = await SendAsync(HttpMethod.Get, Root + "/timelines/" + timelineId + "?includeRecords=true&api-version=7.1");
        var running = (tl?["records"]?.AsArray() ?? new JsonArray())
            .Where(r => r?["type"]?.ToString() == "Task" && r["state"]?.ToString() == "inProgress" && r["parentId"]?.ToString() == jobId).ToList();
        var pages = Path.Combine(agentDir, "_diag", "pages");
        if (!Directory.Exists(pages)) return;
        foreach (var rec in running)
        {
            var id = rec!["id"]!.ToString();
            if (rec["log"] is not null && !_logIds.ContainsKey(id)) continue; // the worker already has a log for it
            var start = rec["startTime"]?.ToString();
            if (!_claimed.ContainsKey(id))
            {
                var files = Directory.GetFiles(pages, "*.log").OrderBy(File.GetCreationTimeUtc).ToList();
                var pick = files.FirstOrDefault(f => !_claimed.ContainsValue(f) && !_doneFiles.Contains(f) &&
                    FirstTimestamp(f) is { } ts && string.CompareOrdinal(ts, DateTime.Parse(start ?? "2000-01-01").ToUniversalTime().ToString("O")) >= 0);
                if (pick is null) continue;
                _claimed[id] = pick; _offset[id] = 0;
            }
            var file = _claimed[id];
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length <= _offset[id]) continue;
            fs.Seek(_offset[id], SeekOrigin.Begin);
            var buf = new byte[fs.Length - _offset[id]];
            var n = await fs.ReadAsync(buf);
            // send whole lines only
            var last = Array.LastIndexOf(buf, (byte)'\n', n - 1);
            if (last < 0) continue;
            if (!_logIds.TryGetValue(id, out var logId))
            {
                var created = await SendAsync(HttpMethod.Post, Root + "/logs?api-version=7.1", new StringContent("{\"path\":\"logs\\\\live-" + id + "\"}", Encoding.UTF8, "application/json"));
                if (created?["id"] is null) continue;
                logId = created["id"]!.GetValue<int>();
                var patched = await SendAsync(new HttpMethod("PATCH"), Root + "/timelines/" + timelineId + "/records?api-version=7.1",
                    new StringContent(new JsonObject { ["count"] = 1, ["value"] = new JsonArray(new JsonObject { ["id"] = id, ["log"] = new JsonObject { ["id"] = logId } }) }.ToJsonString(), Encoding.UTF8, "application/json"));
                if (patched is null) continue;
                _logIds[id] = logId;
            }
            var body = new ByteArrayContent(buf, 0, last + 1);
            body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            if (await SendAsync(HttpMethod.Post, Root + "/logs/" + logId + "?api-version=7.1", body) is not null) _offset[id] += last + 1;
        }
    }
}
