using System.Text.Json.Nodes;
namespace RunnerAgent;

/// <summary>
/// Decides which job identity a stored anchor message runs under. The message comes from the coordinator as the agent
/// received it; Apply may replace the identity fields before the stock worker starts. The default keeps the message as is
/// (the identity is decided later; replace this one class).
/// </summary>
public interface IIdentitySwap { JsonNode Apply(JsonNode message, JsonNode job); }

public sealed class KeepIdentity : IIdentitySwap { public JsonNode Apply(JsonNode message, JsonNode job) => message; }
