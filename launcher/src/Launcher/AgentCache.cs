using System.Diagnostics;
using System.Text.Json;

namespace RunnerAgent;

/// <summary>Finds or downloads the stock Azure Pipelines agent release.</summary>
public static class AgentCache
{
    public const string DefaultVersion = "5.282.0";

    public static string DownloadUrl(string version, string? os = null, string arch = "x64")
    {
        os ??= OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        return $"https://download.agent.dev.azure.com/agent/{version}/pipelines-agent-{os}-{arch}-{version}." + (os == "win" ? "zip" : "tar.gz");
    }

    public static string AgentDir(string cacheRoot, string version) => Path.Combine(cacheRoot, "agent-" + version);

    public static async Task<string> EnsureAsync(HttpClient http, string cacheRoot, string version)
    {
        var dir = AgentDir(cacheRoot, version);
        if (File.Exists(WorkerPath(dir))) return dir;
        Directory.CreateDirectory(dir);
        var win = OperatingSystem.IsWindows();
        var tar = Path.Combine(cacheRoot, "agent-" + version + (win ? ".zip" : ".tar.gz"));
        await using (var s = await http.GetStreamAsync(DownloadUrl(version)))
        await using (var f = File.Create(tar)) await s.CopyToAsync(f);
        if (win) System.IO.Compression.ZipFile.ExtractToDirectory(tar, dir, true);
        else
        {
            var p = Process.Start(new ProcessStartInfo("tar") { ArgumentList = { "xzf", tar, "-C", dir } })!;
            await p.WaitForExitAsync();
            if (p.ExitCode != 0) throw new InvalidOperationException("agent extract failed");
        }
        File.Delete(tar);
        return dir;
    }

    public static string WorkerPath(string agentDir) => Path.Combine(agentDir, "bin", OperatingSystem.IsWindows() ? "Agent.Worker.exe" : "Agent.Worker");

    /// <summary>The settings file the listener's configuration would have written.</summary>
    public static void WriteSettings(string agentDir, string serverUrl, string? agentName = null) =>
        File.WriteAllText(Path.Combine(agentDir, ".agent"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["agentId"] = 1, ["agentName"] = string.IsNullOrWhiteSpace(agentName) ? "runneragent" : agentName, ["poolId"] = 1, ["poolName"] = "Default", ["serverUrl"] = serverUrl,
            ["workFolder"] = "_work", ["acceptTeeEula"] = false, ["disableLogUploads"] = false, ["alwaysExtractTask"] = false,
        }));
}
