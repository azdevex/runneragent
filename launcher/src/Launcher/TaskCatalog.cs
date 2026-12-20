using System.Text.Json;
using System.Text.Json.Nodes;

namespace RunnerAgent;

public record TaskRef(string Id, string Name, string Version);

/// <summary>Task id and exact version lookup from the Azure DevOps task list.</summary>
public class TaskCatalog
{
    readonly Dictionary<string, Dictionary<string, string>> _aliases = new(); // task id -> alias (lower case) -> input name
    readonly List<(string Id, string Name, int Major, int Minor, int Patch, bool Test)> _tasks = new();

    public static TaskCatalog FromJson(string json)
    {
        var c = new TaskCatalog();
        foreach (var t in JsonNode.Parse(json)!["value"]!.AsArray())
        {
            var v = t!["version"]!;
            var al = new Dictionary<string, string>();
            foreach (var i in t["inputs"]?.AsArray() ?? new JsonArray())
                foreach (var a in i?["aliases"]?.AsArray() ?? new JsonArray())
                    if (i?["name"] is { } nm && a is not null) al[a.GetValue<string>().ToLowerInvariant()] = nm.GetValue<string>();
            if (al.Count > 0) c._aliases[t["id"]!.GetValue<string>()] = al;
            c._tasks.Add((t["id"]!.GetValue<string>(), t["name"]!.GetValue<string>(),
                v["major"]!.GetValue<int>(), v["minor"]!.GetValue<int>(), v["patch"]!.GetValue<int>(),
                v["isTest"]?.GetValue<bool>() ?? false));
        }
        return c;
    }

    public static async Task<TaskCatalog> FetchAsync(HttpClient http, string collectionUri, string token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, collectionUri.TrimEnd('/') + "/_apis/distributedtask/tasks?api-version=7.1");
        req.Headers.Authorization = new("Bearer", token);
        using var res = await http.SendAsync(req);
        res.EnsureSuccessStatusCode();
        return FromJson(await res.Content.ReadAsStringAsync());
    }

    /// <summary>The task's input name for an input written under an alias (Azure DevOps maps aliases before the agent sees the step).</summary>
    public string InputName(string taskId, string key) =>
        _aliases.TryGetValue(taskId, out var m) && m.TryGetValue(key.ToLowerInvariant(), out var n) ? n : key;

    /// <summary>"Name@major" (or "Name@major.minor.patch") to id and the highest matching version.</summary>
    public TaskRef Resolve(string spec)
    {
        var at = spec.IndexOf('@');
        if (at < 0) throw new NotSupportedException("task reference without version");
        var name = spec[..at];
        var want = spec[(at + 1)..].Split('.');
        if (!int.TryParse(want[0], out var major)) throw new NotSupportedException("task version is not a major number");
        var hits = _tasks.Where(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && t.Major == major && !t.Test)
            .Where(t => want.Length < 2 || (int.TryParse(want[1], out var mi) && t.Minor == mi)).ToList();
        if (hits.Count == 0) throw new NotSupportedException($"task {name}@{major} not found");
        var best = hits.OrderBy(t => t.Minor).ThenBy(t => t.Patch).Last();
        return new TaskRef(best.Id, best.Name, $"{best.Major}.{best.Minor}.{best.Patch}");
    }
}
