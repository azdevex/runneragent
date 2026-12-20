using System.Text.Json.Nodes;
namespace RunnerAgent;

/// <summary>
/// Decides which job identity a stored anchor message runs under. The message comes from the coordinator as the agent
/// received it. Apply may replace the identity fields before the stock worker starts. Swappable: change only this class.
/// </summary>
public interface IIdentitySwap { JsonNode Apply(JsonNode message, JsonNode job); }

public sealed class KeepIdentity : IIdentitySwap { public JsonNode Apply(JsonNode message, JsonNode job) => message; }

/// <summary>Runs the message as another job of the same plan: job["identity"] = { jobId, jobName, jobDisplayName } (from the coordinator).</summary>
public sealed class SiblingIdentity : IIdentitySwap
{
    public JsonNode Apply(JsonNode message, JsonNode job)
    {
        if (job["identity"] is not JsonObject id) return message;
        var m = message.AsObject();
        m["jobId"] = id["jobId"]!.DeepClone();
        m["jobName"] = id["jobName"]!.DeepClone();
        m["jobDisplayName"] = id["jobDisplayName"]!.DeepClone();
        if (m["variables"] is JsonObject vars)
        {
            void Set(string k, string v) { if (vars[k] is JsonObject o) o["value"] = v; else vars[k] = new JsonObject { ["value"] = v }; }
            Set("system.jobId", id["jobId"]!.GetValue<string>());
            Set("system.jobName", id["jobName"]!.GetValue<string>());
            Set("system.jobDisplayName", id["jobDisplayName"]!.GetValue<string>());
        }
        return m;
    }
}
