using System.Net.Http;
using System.Runtime.InteropServices;

namespace RunnerAgent;

/// <summary>Where the job runs: lines for the first step of the job. Every missing value is written as "unknown"; nothing here may fail or delay the job.</summary>
public static class RunnerInfo
{
    public static string Region(HttpClient http, int timeoutMs = 4000)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            using var req = new HttpRequestMessage(HttpMethod.Get, Environment.GetEnvironmentVariable("RUNNERAGENT_METADATA_URL") ?? "http://169.254.169.254/metadata/instance/compute/location?api-version=2021-02-01&format=text");
            req.Headers.Add("Metadata", "true");
            using var res = http.SendAsync(req, cts.Token).GetAwaiter().GetResult();
            var text = res.IsSuccessStatusCode ? res.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult().Trim() : "";
            return text.Length is > 0 and < 40 && text.All(c => char.IsLetterOrDigit(c) || c == '-') ? text : "unknown";
        }
        catch (Exception e) { LastError = e.GetType().Name; return "unknown"; }
    }

    /// <summary>Why the last region lookup gave unknown (type name only), for the launcher's status line.</summary>
    public static string LastError = "";

    public static string Build(Func<string, string?> env, string region, int cpus, long memoryBytes, long freeDiskBytes, string os)
    {
        string E(string k) => string.IsNullOrWhiteSpace(env(k)) ? "unknown" : env(k)!;
        string Gb(long b) => b > 0 ? (b / 1073741824.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " GB" : "unknown";
        var repo = env("GITHUB_REPOSITORY");
        var runId = env("GITHUB_RUN_ID");
        var server = string.IsNullOrWhiteSpace(env("GITHUB_SERVER_URL")) ? "https://github.com" : env("GITHUB_SERVER_URL")!.TrimEnd('/');
        var run = string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(runId) ? "unknown" : $"{server}/{repo}/actions/runs/{runId}";
        return string.Join("\n", new[]
        {
            "runner: " + run + " (attempt " + E("GITHUB_RUN_ATTEMPT") + ")",
            "runner name: " + E("RUNNER_NAME"),
            "os: " + os + " (" + E("RUNNER_OS") + " " + E("RUNNER_ARCH") + ")",
            "image: " + E("ImageOS") + " " + E("ImageVersion"),
            "cpus: " + (cpus > 0 ? cpus.ToString() : "unknown"),
            "memory: " + Gb(memoryBytes),
            "free disk: " + Gb(freeDiskBytes),
            "region: " + region,
        }) + "\n";
    }

    public static string Collect(HttpClient http, string workDir)
    {
        long mem = 0, disk = 0;
        try { mem = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes; } catch { }
        try { disk = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(workDir))!).AvailableFreeSpace; } catch { }
        string os; try { os = RuntimeInformation.OSDescription; } catch { os = "unknown"; }
        var rsw = System.Diagnostics.Stopwatch.StartNew();
        var region = Region(http);
        Console.WriteLine($"launcher: region lookup took {rsw.ElapsedMilliseconds} ms ({region}{(LastError.Length > 0 ? ", " + LastError : "")})");
        return Build(Environment.GetEnvironmentVariable, region, Environment.ProcessorCount, mem, disk, os);
    }
}
