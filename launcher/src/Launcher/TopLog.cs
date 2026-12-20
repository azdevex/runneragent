using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace RunnerAgent;

/// <summary>Appends text to the job's own top-level log (the log of the job's parent record). Best effort, bounded, never throws.</summary>
public static class TopLog
{
    public static async Task<bool> AppendAsync(HttpClient http, string collectionUri, string projectId, string hubName, string planId, string timelineId, string jobId, string token, string text, int timeoutMs = 5000, bool jobRecord = false)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            var root = collectionUri.TrimEnd('/') + "/" + projectId + "/_apis/distributedtask/hubs/" + hubName + "/plans/" + planId;
            using var get = new HttpRequestMessage(HttpMethod.Get, root + "/timelines/" + timelineId + "?includeRecords=true&api-version=7.1");
            get.Headers.Authorization = new("Bearer", token);
            using var res = await http.SendAsync(get, cts.Token);
            if (!res.IsSuccessStatusCode) return false;
            var records = JsonNode.Parse(await res.Content.ReadAsStringAsync(cts.Token))?["records"]?.AsArray();
            var job = records?.FirstOrDefault(r => r?["id"]?.ToString() == jobId);
            var parent = records?.FirstOrDefault(r => r?["id"]?.ToString() == job?["parentId"]?.ToString());
            var logId = (jobRecord ? job : parent)?["log"]?["id"]?.GetValue<int>();
            if (logId is null) return false;
            using var post = new HttpRequestMessage(HttpMethod.Post, root + "/logs/" + logId + "?api-version=7.1") { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(text)) };
            post.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            post.Headers.Authorization = new("Bearer", token);
            using var r2 = await http.SendAsync(post, cts.Token);
            return r2.IsSuccessStatusCode;
        }
        catch { return false; }
    }
}
